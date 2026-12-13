using System.IO.Compression;
using System.Net;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.CourseMaterialCategory;

internal static partial class Program
{
    private const string FolderFiles = """
        <div class="box generalbox foldertree"><div id="folder_tree0" class="filemanager"><ul>
           <li><a href="/pluginfile.php/800/mod_folder/content/0/Unit%201.pdf?forcedownload=1&amp;rev=4">Unit 1</a></li>
           <li><a href='/pluginfile.php/800/mod_folder/content/0/Weekly/Week%208.zip'>Week 8</a></li>
           <li><a href=/pluginfile.php/800/mod_folder/content/0/Assignment%201.pdf>Assignment</a></li>
           <li><a href="/pluginfile.php/800/mod_folder/content/0/Unit%201.pdf?preview=tinyicon">Duplicate</a></li>
           <li><a href="https://example.invalid/pluginfile.php/800/mod_folder/content/0/foreign.pdf">Foreign</a></li>
           <li><a href="/pluginfile.php/800/mod_folder/intro/0/intro.pdf">Wrong file area</a></li>
           <li><a href="/pluginfile.php/800/mod_folder/content/0/invalid%2Fpath.pdf">Invalid path</a></li>
           <!-- <a href="/pluginfile.php/800/mod_folder/content/0/comment.pdf">Comment</a> -->
           <script>const template = '<a href="/pluginfile.php/800/mod_folder/content/0/script.pdf">Script</a>';</script>
        </ul></div></div>
        <a href="/pluginfile.php/801/mod_folder/content/0/outside.pdf">Outside the tree</a>
        """;

    private static async Task CourseFolderLinks()
    {
        int requests = 0;
        MoodleClient client = Client((jar, request, _) =>
        {
            requests++;
            Equal(HttpMethod.Get, request.Method);
            Equal("/mod/folder/view.php?id=744626", request.RequestUri!.PathAndQuery);
            Expect(jar.GetCookies(request.RequestUri)["MoodleSession"] is not null, "Expected the active Moodle session.");
            return Task.FromResult(Html(FolderFiles));
        });
        MoodleFolderResult result = await client.GetCourseFolderAsync(744626, [Cookie]);
        Equal(ProbeStatus.Success, result.Status);
        Equal("Unit 1.pdf|Week 8.zip|Assignment 1.pdf", string.Join('|', result.Files!.Select(file => file.FileName)));
        Equal("Weekly", result.Files![1].Subfolders.Single());
        Expect(result.Files!.All(file => file.Url.Query == "?forcedownload=1"), "Links must point to original files.");
        Equal(1, requests);
    }

    private static async Task CourseInlineFolder()
    {
        int requests = 0;
        MoodleClient client = Client((_, request, _) =>
        {
            requests++;
            return Task.FromResult(request.RequestUri!.AbsolutePath == "/mod/folder/view.php"
                ? FileRedirect("/course/section.php?id=123") : Html($"""
                    <div id="module-13"><div class="foldertree"><a href="/pluginfile.php/8/mod_folder/content/0/other.pdf">other</a></div></div>
                    <div id="module-14"><div class="wrapper">{FolderFiles}</div></div>
                    <div id="module-15"><div class="foldertree"><a href="/pluginfile.php/9/mod_folder/content/0/another.pdf">other</a></div></div>
                    """));
        });
        var result = await client.GetCourseFolderAsync(14, [Cookie]);
        Equal(ProbeStatus.Success, result.Status);
        Equal(3, result.Files!.Count);
        Equal(2, requests);
    }

    private static async Task FolderAndMetadataFailures()
    {
        foreach (var (location, expected) in new[]
        {
            ("/login/index.php", ProbeStatus.AuthenticationRequired),
            ("https://example.invalid/course/view.php?id=1", ProbeStatus.UnexpectedResponse),
            ("/mod/folder/view.php?id=45", ProbeStatus.UnexpectedResponse)
        })
        {
            int requests = 0;
            var client = Client((_, _, _) => { requests++; return Task.FromResult(FileRedirect(location)); });
            Equal(expected, (await client.GetCourseFolderAsync(44, [Cookie])).Status);
            Equal(1, requests);
        }

        var forbidden = Client((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)));
        Equal(ProbeStatus.PermissionDenied, (await forbidden.GetCourseFolderAsync(44, [Cookie])).Status);
        var missingTree = Client((_, _, _) => Task.FromResult(Html("<div>Missing folder view</div>")));
        Equal(ProbeStatus.UnexpectedResponse, (await missingTree.GetCourseFolderAsync(44, [Cookie])).Status);

        int metadataRequests = 0;
        var headOnly = Client((_, request, _) =>
        {
            metadataRequests++;
            Equal(HttpMethod.Head, request.Method);
            Equal("/mod/resource/view.php?id=5&redirect=1", request.RequestUri!.PathAndQuery);
            return Task.FromResult(FileRedirect("/pluginfile.php/90/mod_resource/content/2/Lab%203.pdf"));
        });
        MoodleCourseFileResult metadata = await headOnly.GetCourseFileMetadataAsync(5, [Cookie]);
        Equal("Lab 3.pdf", metadata.FileName);
        Equal<long?>(2, metadata.Version?.ResourceRevision);
        Equal(1, metadataRequests);

        var fallback = Client((_, request, _) => Task.FromResult(request.Method == HttpMethod.Head
            ? new HttpResponseMessage(HttpStatusCode.MethodNotAllowed) : FileRedirect("/login/index.php")));
        Equal(ProbeStatus.AuthenticationRequired, (await fallback.GetCourseFileMetadataAsync(5, [Cookie])).Status);
    }

    private static async Task FolderFileVersionUsesValidatedHeadUrl()
    {
        var file = new MoodleFolderFile(
            new Uri("https://l.xmu.edu.my/pluginfile.php/800/mod_folder/content/0/Unit%201.pdf?forcedownload=1", UriKind.Absolute),
            "Unit 1.pdf", []);
        int requests = 0;
        var client = Client((_, request, _) =>
        {
            requests++;
            Equal(HttpMethod.Head, request.Method);
            Equal("/pluginfile.php/800/mod_folder/content/0/Unit%201.pdf?forcedownload=1", request.RequestUri!.PathAndQuery);
            return Task.FromResult(HeadMetadataResponse(HttpStatusCode.OK, "\"folder-v1\"", null, 23));
        });

        MoodleCourseFileResult result = await client.GetFolderFileVersionAsync(file, [Cookie]);
        Equal(ProbeStatus.Success, result.Status);
        Equal(1, requests);
        Equal("\"folder-v1\"", result.Version?.StrongETag);
        Equal<long?>(23, result.Version?.ContentLength);
        Equal<long?>(null, result.Version?.ResourceRevision);

        var invalidFile = file with { Url = new Uri("https://example.invalid/pluginfile.php/800/mod_folder/content/0/Unit%201.pdf?forcedownload=1") };
        var noRequestClient = Client((_, _, _) =>
        {
            throw new InvalidOperationException("An invalid folder URL must not be requested.");
        });
        Equal(ProbeStatus.UnexpectedResponse, (await noRequestClient.GetFolderFileVersionAsync(invalidFile, [Cookie])).Status);
    }

    private static async Task BatchFolderSelections()
    {
        using var output = new BatchTestFolder();
        byte[] originalZip = [0x50, 0x4b, 0x05, 0x06, .. new byte[18]];
        var transfers = new List<string>();
        var client = Client((_, request, _) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/mod/folder/view.php") return Task.FromResult(Html(FolderFiles));
            Expect(path.StartsWith("/pluginfile.php/800/mod_folder/content/0/"), "An unselected activity was requested.");
            Equal("?forcedownload=1", request.RequestUri.Query);
            transfers.Add(path);
            return Task.FromResult(path.EndsWith(".zip") ? BatchAttachment("Wrong name.zip", originalZip) :
                BatchAttachment("Wrong name.pdf", Bytes("lecture original")));
        });
        var course = new BatchDownloadCourse(13587, "CST403 Databases", [new("Week 1",
            [BatchItem(744626, "folder") with { Name = "Lecture Notes" }, BatchItem(2)])], new HashSet<long> { 744626 });
        var batch = new CourseBatchDownload(client, [course], output.Path, "2026/09");
        var preview = await batch.PrepareAsync([Cookie]);
        Equal(0, transfers.Count);
        Equal(3, preview.Files.Count);
        Expect(!Directory.EnumerateFileSystemEntries(output.Path).Any(), "Preparation only reads metadata.");
        Equal(new(Lecture), preview.Files[0].Assessment.Classification);
        Equal("Lecture Notes", preview.Files[0].Assessment.FolderName);
        Equal("Lecture Notes / Weekly", preview.Files[1].SourceFolder);
        Equal(new(Assignment), preview.Files[2].Assessment.Classification);
        batch.Confirm([new(preview.Files[0].Id, Tutorial, true), new(preview.Files[1].Id, Tutorial, true)]);
        BatchDownloadSummary summary = await batch.RunAsync([Cookie]);
        Equal(2, summary.SavedCount);
        Equal(2, transfers.Count);
        Equal(0, summary.ClassificationReviews.Count);
        byte[] savedZip = await File.ReadAllBytesAsync(Path.Combine(summary.OutputDirectory, course.Name, "Tutorial", "Week 8.zip"));
        Expect(savedZip.SequenceEqual(originalZip), "The Moodle ZIP must be byte-for-byte unchanged.");
        using var archive = ZipFile.OpenRead(summary.ArchivePath!);
        Equal("CST403 Databases/Tutorial/Unit 1.pdf|CST403 Databases/Tutorial/Week 8.zip",
            string.Join('|', archive.Entries.Select(entry => entry.FullName)));
        using var copy = new MemoryStream();
        await archive.Entries[1].Open().CopyToAsync(copy);
        Expect(copy.ToArray().SequenceEqual(originalZip), "The archive must retain the nested ZIP bytes.");
    }

    private static async Task BatchRetryPreparation()
    {
        using var output = new BatchTestFolder();
        int folderScans = 0;
        int metadataRequests = 0;
        var client = Client((_, request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/mod/folder/view.php")
                return Task.FromResult(++folderScans == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Html(FolderFiles));
            Equal(HttpMethod.Head, request.Method);
            metadataRequests++;
            return Task.FromResult(BatchAttachment("Handout.pdf", []));
        });
        var batch = new CourseBatchDownload(client,
            [new(101, "Course", [new("Week 1", [BatchItem(44, "folder"), BatchItem(5)])])], output.Path);
        var first = await batch.PrepareAsync([Cookie]);
        Equal(BatchDownloadError.ReadFailed, first.Failures.Single().Error);
        var next = await batch.PrepareAsync([Cookie]);
        Equal(0, next.Failures.Count);
        Equal(4, next.Files.Count);
        Equal(first.Files.Single().Id, next.Files.Single(file => file.FileName == "Handout.pdf").Id);
        Equal(2, folderScans);
        Equal(1, metadataRequests);
        try { await batch.RunAsync([Cookie]); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("A prepared batch ran before confirmation.");
    }
}

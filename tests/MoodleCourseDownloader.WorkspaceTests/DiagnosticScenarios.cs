using System.IO.Compression;
using System.Text.Json;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    internal async Task RunDiagnosticScenariosAsync()
    {
        await VerifyFirstOpenMissingDownloadAsync();

        string root = AccountPath("diagnostic-scenarios");
        string local = Path.Combine(root, "course-files");
        const string tutorial = "Tutorial 11 fixture.pdf";
        const int newerFile = 15;
        var fixture = new MoodleFixture { AddPrimaryFile = true };
        fixture.RemoteNames[newerFile] = tutorial;
        fixture.SetRemoteVersion(11, "\"known-v1\"", MoodleFixture.Bytes(11));
        var store = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        store.Add("fixture-first", "fixture-first-pass");
        var account = store.Load().DefaultAccount!;
        var libraries = new CourseLibraryStore(Path.Combine(root, "library"));
        var library = new CourseLibraryState(persist: snapshot => libraries.Save(account, snapshot));
        string lecture = Directory.CreateDirectory(Path.Combine(local, "Lecture")).FullName;
        string tutorials = Directory.CreateDirectory(Path.Combine(local, "Tutorial")).FullName;
        string original = Path.Combine(lecture, MoodleFixture.Name(11));
        byte[] existingBytes = MoodleFixture.Bytes(11);
        await File.WriteAllBytesAsync(original, existingBytes);
        Check(library.SetCategoryDirectory(101, "Lecture", lecture) && library.SetCategoryDirectory(101, "Tutorial", tutorials) &&
            library.SetOverrides(new Dictionary<string, string?>
        {
            ["101:11"] = "Lecture", ["101:12"] = "Assignment", ["101:15"] = "Tutorial"
        }), "Seed the temporary library with an existing lecture, a configured missing tutorial, and an unconfigured assignment.");

        string archive = Path.Combine(root, "diagnostic.zip");
        var destinations = new Queue<string?>([null, archive, archive, Path.Combine(root, "missing-parent", "fail.zip")]);
        using var log = new DiagnosticLog(Path.Combine(root, "Logs"), typeof(WorkspaceForm).Assembly.GetName().Version!);
        log.Record(DiagnosticEvent.App, DiagnosticState.Started);
        var test = new WorkspaceScenarios(root, null, fixture, store, "profile", WorkspaceCatalogTiming.Default with { Background = false },
            pick: (_, _) => throw new InvalidOperationException("The configured library needs no destination picker."),
            diagnosticLog: log, pickLogArchive: () => destinations.Dequeue());
        using var window = test.Form;
        window.ShowInTaskbar = false;
        window.Show();
        try
        {
            await WaitUntil(() => test._browser.CoreWebView2?.Source == "https://moodle-workspace.example/index.html", "diagnostics WebView2 navigation");
            await test.OpenCourseLibraryReviewAsync(5);
            await test.WaitLibraryStateAsync("101:15", "Missing");
            await test.WaitLibraryStateAsync("101:11", "ExistingUnknown");
            await test.WaitLibraryStateAsync("101:12", "Unconfigured");
            int row = await test.ReviewRowIdAsync("101:15");
            int existing = await test.ReviewRowIdAsync("101:11");
            int unconfigured = await test.ReviewRowIdAsync("101:12");
            await test.Eval<bool>("([...state.review.files.values()].forEach(file => setReviewCheck(file, false)), renderReview(), true)");
            await test.Click($"#check-{row}");
            await test.Click(RowSelector(existing, ".library-status-actions button:first-child"));
            long previousGeneration = await test.Eval<long>("state.review.libraryStatus.generation");
            fixture.HoldMetadata = 11;
            await test.Click("#libraryPanel > summary");
            await test.Click("#libraryRefresh");
            await fixture.MetadataStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await test.WaitJs($"state.review.libraryStatus?.checking && state.review.libraryStatus.generation > {previousGeneration} && " +
                $"state.review.files.get({row}).libraryCheckingStatus?.status === 'Missing'", "refreshed local results during the held HEAD");
            long generation = await test.Eval<long>("state.review.libraryStatus.generation");
            Check(await test.Eval<bool>($"$('check-{row}').checked && canCheckFile(state.review.files.get({row})) && " +
                $"state.review.files.get({existing}).updateMode === 'KeepBoth' && state.review.files.get({existing}).checked && " +
                "$('chooseLocation').disabled"), "One eligible missing file must not enable a mixed batch with a checked save-as decision.");

            Task<bool> PostConfirmationAsync(long offeredGeneration, params int[] ids) => test.Eval<bool>($$"""
                (() => {
                    const review = state.review;
                    const selection = {{JsonSerializer.Serialize(ids)}}.map(id => {
                        const file = review.files.get(id);
                        return { id, category: file.category, manuallyClassified: file.manual,
                            updateMode: file.updateMode, updateToken: file.updateToken };
                    });
                    $('toast').hidden = true;
                    send('chooseLocation', { reviewId: review.id, revision: review.revision, libraryGeneration: {{offeredGeneration}}, selection });
                    return true;
                })()
                """);
            const string waitForVerification = "!$('toast').hidden && $('toast').textContent === '本地与远端状态检查完成后再确认下载。'";
            await test.Eval<bool>("chooseLocation(); true;");
            await PostConfirmationAsync(generation, row, existing);
            await test.WaitJs(waitForVerification, "host rejects the entire mixed confirmation while the HEAD is held");

            // Same render should not repeat a log row; an unknown reason or a missing count is rejected by the host.
            await test.Eval<bool>("""
                (() => {
                    for (let i=0; i<10; i++) renderReviewControls();
                    const snapshot = { reviewId: state.review.id, revision: state.review.revision, total: 777777777,
                        selected: 1, eligible: 0, selectable: 1, visible: 1 };
                    send('downloadAvailability', { ...snapshot, blockers: ['NoEligibleSelection', 'private-unrecognized-code'] });
                    delete snapshot.selected;
                    send('downloadAvailability', { ...snapshot, blockers: ['NoEligibleSelection'] });
                    return true;
                })()
                """);
            await test.Click($"#check-{unconfigured}");
            await test.Click(RowSelector(existing, ".library-status-actions button:last-child"));
            Check(await test.Eval<bool>($"$('check-{unconfigured}').checked && !$('check-{existing}').checked && $('chooseLocation').disabled"),
                "A checked row requiring a temporary destination must not be omitted during remote verification.");
            await PostConfirmationAsync(generation, row, unconfigured);
            await test.WaitJs(waitForVerification, "host rejects the entire batch that would require a destination picker");
            await test.Click($"#check-{unconfigured}");
            await test.WaitJs($"state.review.libraryStatus?.checking && $('check-{row}').checked && !$('chooseLocation').disabled",
                "the remaining configured missing file becomes actionable before releasing the HEAD");
            await PostConfirmationAsync(previousGeneration, row);
            await test.WaitJs("!$('toast').hidden && $('toast').textContent === '分类、位置或版本选择有变化，请核对后重新确认。'",
                "host rejects a previous library generation even for the same missing selection");
            Check(!fixture.ReleaseMetadata.Task.IsCompleted && !fixture.MetadataCancelled.Task.IsCompleted && fixture.Transfers.IsEmpty,
                "Rejected requests neither transfer nor restart the held verification.");
            await test.Click("#chooseLocation");
            await test.WaitNewLibraryDownloadAsync();
            await fixture.MetadataCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            string downloaded = Path.Combine(tutorials, tutorial);
            Check(!fixture.ReleaseMetadata.Task.IsCompleted && fixture.Transfers.SequenceEqual([newerFile]) &&
                File.ReadAllBytes(downloaded).SequenceEqual(MoodleFixture.Bytes(newerFile)) &&
                File.ReadAllBytes(original).SequenceEqual(existingBytes), "Only the selected tutorial was saved; existing bytes were not overwritten.");
            Console.WriteLine("PASS refresh: mixed update, temporary destination and stale generation rejected; one missing file saved before HEAD reply; existing file unchanged");

            await test.Click("#navSettings");
            Check(await test.Eval<bool>("$('logsHeading').textContent === '日志' && $('packLogs').textContent === '打包日志'"), "Chinese log actions.");
            await test.Click("#packLogs");
            await test.WaitJs("!$('packLogs').disabled && !$('packLogs').hasAttribute('aria-busy')", "restored button after cancelling ZIP selection");
            Check(!File.Exists(archive) && destinations.Count == 3, "Cancelling export creates no ZIP.");
            await test.Click("#packLogs");
            await test.WaitJs("!$('packLogs').disabled && !$('toast').hidden && $('toast').textContent === '日志已打包。'", "Chinese ZIP export success");
            byte[] zipBytes = File.ReadAllBytes(archive);

            await test.SetInterfaceLanguageAsync(UiStrings.English);
            Check(await test.Eval<bool>("$('logsHeading').textContent === 'Logs' && $('packLogs').textContent === 'Export logs'"), "English log actions.");
            await test.Click("#packLogs");
            await test.WaitJs("$('toast').textContent === 'That ZIP already exists. Choose another filename.' && !$('packLogs').disabled",
                "ZIP no-overwrite feedback in English");
            Check(File.ReadAllBytes(archive).SequenceEqual(zipBytes), "An existing log archive is not replaced.");
            await test.Click("#packLogs");
            await test.WaitJs("$('toast').textContent === 'Could not export logs. Try again.' && !$('packLogs').disabled",
                "ZIP unavailable destination feedback in English");
            Console.WriteLine("PASS settings: Chinese and English log export, cancellation, no overwrite and write failure feedback");

            using var zip = ZipFile.OpenRead(archive);
            string text = string.Concat(zip.Entries.Select(entry =>
            {
                Check(entry.FullName.StartsWith("runtime-", StringComparison.Ordinal) && entry.FullName.EndsWith(".jsonl", StringComparison.Ordinal),
                    "Log archive contents only.");
                using var reader = new StreamReader(entry.Open());
                return reader.ReadToEnd();
            }));
            Check(new[] { tutorial, MoodleFixture.LongFileName, MoodleFixture.PrimaryCourse, "fixture-first", "MoodleSession", "course-files",
                "777777777", "private-unrecognized-code", "diagnostic.zip", "l.xmu.edu.my" }.All(value => !text.Contains(value, StringComparison.Ordinal)),
                "Log payload rejects unexpected WebView fields and excludes user-facing data.");
            var rows = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            bool Row(JsonElement entry, string kind, string status) => entry.GetProperty("event").GetString() == kind && entry.GetProperty("status").GetString() == status;
            bool Availability(JsonElement entry, string status, int selected, int eligible) => Row(entry, "DownloadAvailability", status) &&
                entry.GetProperty("selected").GetInt32() == selected && entry.GetProperty("eligible").GetInt32() == eligible;
            bool Held(JsonElement entry) => Availability(entry, "Blocked", 2, 1) &&
                entry.GetProperty("blockers").EnumerateArray().Any(flag => flag.GetString() == "LibraryChecking");
            int before = Array.FindIndex(rows, Held);
            int after = Array.FindIndex(rows, before + 1, row => Availability(row, "Enabled", 1, 1));
            int saved = Array.FindIndex(rows, row => Row(row, "Download", "Completed") && row.GetProperty("saved").GetInt32() == 1);
            Check(before >= 0 && after > before && saved > after &&
                rows[before].GetProperty("review").GetInt64() == rows[after].GetProperty("review").GetInt64(),
                "The ZIP records a held mixed selection, then enables and saves the missing-only selection for the same review.");
            var snapshots = rows.Where(row => row.GetProperty("event").GetString() == "DownloadAvailability")
                .Select(row => string.Join('|', new[] { "review", "status", "files", "selected", "eligible", "selectable", "visible", "blockers" }
                    .Select(key => row.GetProperty(key).GetRawText()))).ToArray();
            Check(!snapshots.Zip(snapshots.Skip(1)).Any(pair => pair.First == pair.Second),
                "Repeated identical renders do not produce repeated availability rows.");
            bool ConfirmationBlocked(JsonElement entry, string reason) => Row(entry, "Confirmation", "Blocked") &&
                entry.GetProperty("reason").GetString() == reason;
            Check(rows.Any(row => Row(row, "SessionProbe", "Ready")) && rows.Any(row => Row(row, "Scan", "Completed")) &&
                rows.Any(row => Row(row, "LibraryCheck", "Completed")) && rows.Any(row => Row(row, "LibraryCheck", "Cancelled")) &&
                rows.Count(row => ConfirmationBlocked(row, "LibraryChecking")) == 2 &&
                rows.Count(row => ConfirmationBlocked(row, "SelectionChanged")) == 1 && rows.Any(row => Row(row, "Confirmation", "Completed")),
                "Export contains session, scan, verification cancellation, the expected confirmation outcomes and successful transfer events.");
            Console.WriteLine("PASS ZIP evidence: mixed selection blocked, missing-only enabled, one file saved; no duplicate availability rows or sensitive data");
            Console.WriteLine("4/4 diagnostic WebView2 scenarios passed.");
        }
        finally
        {
            fixture.ReleaseMetadata.TrySetResult();
            window.Close();
        }
    }

    private async Task VerifyFirstOpenMissingDownloadAsync()
    {
        string root = AccountPath("first-missing-download");
        string local = Path.Combine(root, "course-files");
        const int presentFile = 131;
        const int absentFile = 15;
        var fixture = new MoodleFixture { AddPrimaryFile = true, HoldMetadata = presentFile };
        var store = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        store.Add("fixture-first", "fixture-first-pass");
        var account = store.Load().DefaultAccount!;
        var libraries = new CourseLibraryStore(Path.Combine(root, "library"));
        var library = new CourseLibraryState(persist: snapshot => libraries.Save(account, snapshot));
        string original = Path.Combine(Directory.CreateDirectory(Path.Combine(local, "Lab")).FullName, MoodleFixture.Name(presentFile));
        await File.WriteAllBytesAsync(original, MoodleFixture.Bytes(presentFile));
        Check(library.SetRoot(101, local) && library.SetOverrides(new Dictionary<string, string?> { ["101:15"] = "Tutorial" }),
            "Seed a local folder member, whose version HEAD is separate from discovering the course directory.");

        var test = new WorkspaceScenarios(root, null, fixture, store, "profile", WorkspaceCatalogTiming.Default with { Background = false },
            pick: (_, _) => throw new InvalidOperationException("A locally verified, configured missing file needs no picker."));
        using var window = test.Form;
        window.ShowInTaskbar = false;
        window.Show();
        try
        {
            await WaitUntil(() => test._browser.CoreWebView2?.Source == "https://moodle-workspace.example/index.html", "first-open WebView2 navigation");
            await test.WaitForCourse101();
            await test.Click("#organizeCourse");
            await fixture.MetadataStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await test.WaitJs("state.view === 'review' && !state.review.scanning && state.review.libraryStatus?.checking && " +
                "[...state.review.files.values()].some(f => f.key === '101:15' && f.libraryCheckingStatus?.status === 'Missing')",
                "first open has a verified local absence and an outstanding existing-file version request");

            int row = await test.ReviewRowIdAsync("101:15");
            Check(await test.Eval<bool>($"$('check-{row}').checked && !$('chooseLocation').disabled"),
                "First open must enable the verified missing file while the unrelated version reply is still held.");
            await test.Eval<bool>($"for (const file of state.review.files.values()) setReviewCheck(file, file.id === {row}); renderReview(); true;");
            Check(!fixture.ReleaseMetadata.Task.IsCompleted && !fixture.MetadataCancelled.Task.IsCompleted &&
                await test.Eval<bool>($"$('check-{row}').checked && canCheckFile(state.review.files.get({row})) && !$('chooseLocation').disabled"),
                "A single verified missing selection stays enabled without touching Week preferences.");

            await test.Click("#chooseLocation");
            await test.WaitNewLibraryDownloadAsync();
            await fixture.MetadataCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            string downloaded = Path.Combine(local, "Tutorial", MoodleFixture.Name(absentFile));
            Check(!fixture.ReleaseMetadata.Task.IsCompleted && fixture.Transfers.SequenceEqual([absentFile]) &&
                File.ReadAllBytes(downloaded).SequenceEqual(MoodleFixture.Bytes(absentFile)) &&
                File.ReadAllBytes(original).SequenceEqual(MoodleFixture.Bytes(presentFile)),
                "First open saves just the selected original bytes, without releasing the version gate or touching the existing file.");
            Console.WriteLine("PASS first open: held version HEAD, enabled missing-only download, one original file saved; existing folder member unchanged");
        }
        finally
        {
            fixture.ReleaseMetadata.TrySetResult();
            window.Close();
        }
    }
}

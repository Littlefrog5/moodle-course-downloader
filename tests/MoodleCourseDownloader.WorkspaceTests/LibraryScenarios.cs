using System.Text;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    private const string LibraryCustomCategory = "Reading Notes";

    internal async Task RunLibraryScenariosAsync()
    {
        string root = AccountPath("library-scenarios");
        Directory.CreateDirectory(root);
        var fixture = new MoodleFixture();
        fixture.SetRemoteVersion(11, "\"v1\"", MoodleFixture.Bytes(11));
        fixture.SetRemoteVersion(12, "\"v1\"", MoodleFixture.Bytes(12));
        var store = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        store.Add("fixture-first", "fixture-first-pass");
        var timing = CatalogTestTiming with { Background = false };
        string defaultRoot = Path.Combine(root, "course-default");
        string assignmentPath = Path.Combine(root, "assignment-direct");
        string customPath = Path.Combine(root, "reading-notes-direct");

        await RunCatalogWindowAsync(root, fixture, store, "library-configure", timing,
            test => test.ConfigureAndDownloadLibraryAsync(root, defaultRoot, assignmentPath, customPath));
        await RunCatalogWindowAsync(root, fixture, store, "library-restart", timing,
            test => test.VerifyLibraryRestartAsync(defaultRoot, assignmentPath, customPath));

        store.Add("fixture-second", "fixture-second-pass");
        store.SetDefault(store.Load().Accounts.Single(account => account.Username == "fixture-second"));
        await RunCatalogWindowAsync(root, fixture, store, "library-other-account", timing,
            test => test.VerifyLibraryAccountIsolationAsync());

        string scanRoot = Path.Combine(root, "scan-in-progress");
        Directory.CreateDirectory(scanRoot);
        var scanFixture = new MoodleFixture { AdditionalPrimaryFiles = 6, HoldMetadata = 46 };
        var scanStore = new AccountStore(Path.Combine(scanRoot, "accounts.dpapi"));
        scanStore.Add("fixture-first", "fixture-first-pass");
        await RunCatalogWindowAsync(scanRoot, scanFixture, scanStore, "library-slow-scan", timing,
            test => test.OrganizeWhileLibraryScanRunsAsync(scanFixture));

        await RunCourseRootMatchingAsync(timing);
        Console.WriteLine("5/5 library WebView2 scenarios passed: configured paths, custom categories, course-root matching, missing-only transfers, update notice/choices, local edits/conflicts, restart, account isolation, and scan-time filter/checkbox/move/undo.");
    }

    private async Task RunCourseRootMatchingAsync(WorkspaceCatalogTiming timing)
    {
        string root = AccountPath("course-root-matching");
        var fixture = new MoodleFixture();
        var store = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        store.Add("fixture-first", "fixture-first-pass");
        var account = store.Load().DefaultAccount!;
        var library = new CourseLibraryStore(Path.Combine(root, "library"));
        var state = new CourseLibraryState(persist: snapshot => library.Save(account, snapshot));
        string coursePath = Path.Combine(root, "course");
        string lecture = Directory.CreateDirectory(Path.Combine(coursePath, "Lecture")).FullName;
        string tutorial = Directory.CreateDirectory(Path.Combine(coursePath, "资料", "Tutorial")).FullName;
        string existing = Path.Combine(lecture, MoodleFixture.Name(11));
        await File.WriteAllBytesAsync(existing, AnnotatedPdf);
        string ambiguousFirst = Path.Combine(lecture, MoodleFixture.Name(12));
        string ambiguousSecond = Path.Combine(tutorial, MoodleFixture.Name(12));
        await File.WriteAllBytesAsync(ambiguousFirst, MatchingPdf);
        await File.WriteAllBytesAsync(ambiguousSecond, AnnotatedPdf);
        Check(state.SetRoot(101, coursePath) &&
            state.SetOverrides(new Dictionary<string, string?> { ["101:11"] = "Others", ["101:12"] = "Others" }),
            "Seed a course root with existing copies outside their proposed destination.");

        await RunCatalogWindowAsync(root, fixture, store, "root-matching", timing, async test =>
        {
            await test.OpenCourseLibraryReviewAsync(4);
            int row = await test.ReviewRowIdAsync("101:11");
            Check(await test.RowText(MoodleFixture.Name(11), ".category-cell") == "Others" &&
                await test.Eval<bool>($$"""
                    (() => {
                        const status = document.querySelector({{Js(RowSelector(row, ".library-status-cell"))}});
                        return status.dataset.status === 'ExistingElsewhere' && status.textContent.includes({{Js(existing)}}) &&
                            document.querySelector('#check-{{row}}').disabled && !status.querySelector('.library-status-actions button');
                    })()
                    """), "The Others row shows its real Lecture path and does not offer a write.");
            await test.WaitLibraryStateAsync("101:12", "Ambiguous");
            if (await test.Eval<bool>("$('toggleDownloadChecks').textContent.startsWith('取消')"))
                await test.Click("#toggleDownloadChecks");
            await test.Click("#toggleDownloadChecks");
            Check(await test.Eval<int>("[...state.review.files.values()].filter(f => f.checked && canCheckFile(f)).length") == 2 &&
                fixture.Transfers.IsEmpty && await test.Eval<bool>("$('chooseLocation').textContent === '下载 2 份'"),
                "Only the two genuinely missing files become transferable before confirmation.");
            await test.Click("#chooseLocation");
            await test.WaitNewLibraryDownloadAsync();
            Check(fixture.Transfers.Order().SequenceEqual([131, 132]), "Moodle GET is sent only for missing files 131 and 132.");
            CheckDisk(coursePath, 131);
            CheckDisk(coursePath, 132);
        });
        Check((await File.ReadAllBytesAsync(existing)).SequenceEqual(AnnotatedPdf) &&
            (await File.ReadAllBytesAsync(ambiguousFirst)).SequenceEqual(MatchingPdf) &&
            (await File.ReadAllBytesAsync(ambiguousSecond)).SequenceEqual(AnnotatedPdf) &&
            Directory.EnumerateFiles(coursePath, MoodleFixture.Name(11), SearchOption.AllDirectories).Single() == existing &&
            library.Load(account)!.Files.All(file => file.Key is not ("101:11" or "101:12")),
            "No duplicate, move, overwrite or baseline is created for the existing/ambiguous copies.");
        Console.WriteLine("PASS course-root existence: Lecture → proposed Others is skipped, both ambiguous copies stay, and Moodle GET = [131,132].");
    }

    private async Task ConfigureAndDownloadLibraryAsync(string root, string defaultRoot,
        string assignmentPath, string customPath)
    {
        await WaitForCourse101();
        await Click("#organizeCourse");
        await WaitJs("!document.getElementById('reviewView').hidden && !state.review.scanning && state.review.files.size === 4",
            "initial course library review");
        await Click("#libraryPanel summary");
        await WaitJs("document.getElementById('libraryPanel').open", "expanded library location controls");

        await Click("#libraryAddCategory");
        await Change("#libraryCategoryName", LibraryCustomCategory);
        await Click("#libraryCategoryForm button[type='submit']");
        await WaitJs($"state.review.libraryCourses?.some(course => course.courseId === 101 && " +
            $"course.categories.some(category => category.name === {Js(LibraryCustomCategory)}))", "custom library category");
        string customId = await CustomCategoryIdAsync(LibraryCustomCategory);

        await MoveFileToCategoryAsync("101:11", customId);
        await MoveFileToCategoryAsync("101:12", "Assignment");
        await ClickCategoryFolderAsync(101, customId);
        await WaitJs("document.querySelectorAll('.review-row').length === 1 && " +
            "[...state.review.files.values()].some(file => file.key === '101:11' && file.category === " +
            $"{Js(customId)})", "custom category filter");
        Check(await Eval<bool>($"document.querySelector('.review-filter-chip[aria-pressed=true]')?.textContent.includes({Js(LibraryCustomCategory)}) && " +
            "document.getElementById('reviewViewCount').textContent === '1/4 份'"),
            "The active filter names the category once, alongside the visible/total count.");
        await Change("#reviewFilter", "all");

        var paths = new Queue<string>([defaultRoot, assignmentPath, customPath]);
        _testCatalogPicker = () =>
        {
            Check(paths.TryDequeue(out string? selected), "Unexpected extra library path picker.");
            Directory.CreateDirectory(selected!);
            return selected;
        };
        await PickLibraryLocationAsync("默认文件夹");
        await WaitForLibraryPathAsync("rootDirectory", defaultRoot);
        await PickLibraryLocationAsync("Assignment");
        await WaitForCategoryPathAsync("Assignment", assignmentPath);
        await PickLibraryLocationAsync(LibraryCustomCategory);
        await WaitForCategoryPathAsync(LibraryCustomCategory, customPath);
        Check(paths.Count == 0, "Each configured library path used exactly one temporary picker result.");
        await WaitLibraryInspectionAsync();

        var configuration = await Eval<LibraryConfigurationView>("""
            (() => {
                const files = [...state.review.files.values()];
                return {
                    paths: Object.fromEntries(files.map(file => [file.fileName, file.libraryStatus?.path || ''])),
                    customId: state.review.libraryCourses.find(course => course.courseId === 101)
                        .categories.find(category => category.name === "Reading Notes").id
                };
            })()
            """);
        Check(configuration.paths.Count == 4 && configuration.paths.Values.All(path => Path.IsPathFullyQualified(path)) &&
            configuration.customId == customId,
            "Every recognized file has a resolved library target before download.");
        Check(string.Equals(Path.GetDirectoryName(configuration.paths[MoodleFixture.Name(11)]), customPath, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.GetDirectoryName(configuration.paths[MoodleFixture.Name(12)]), assignmentPath, StringComparison.OrdinalIgnoreCase),
            "Custom and built-in category directories are direct paths, independent from the course root.");
        Check(_fixture.Transfers.IsEmpty, "Configuring paths and scanning statuses never transfers file bodies.");

        await SelectOnlyMissingFilesAsync();
        Check(await Eval<int>("[...state.review.files.values()].filter(file => file.checked && file.libraryStatus?.status === 'Missing').length") == 4,
            "The first transfer selects only the four locally missing files.");
        var expectedPaths = configuration.paths;
        await Click("#chooseLocation");
        await WaitNewLibraryDownloadAsync();
        Check(_fixture.Transfers.Order().SequenceEqual([11, 12, 131, 132]),
            "The initial library download transfers only the four missing Moodle files.");
        foreach ((string name, string path) in expectedPaths)
        {
            int id = FileId(name);
            Check(File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(MoodleFixture.Bytes(id)),
                $"Original Moodle bytes were saved at the configured target for {name}.");
        }

        var savedAccount = _accountStore.Load().Accounts.Single(account => account.Username == "fixture-first");
        var manifest = new CourseLibraryStore(Path.Combine(root, "library")).Load(savedAccount);
        Check(manifest is { } savedManifest &&
            savedManifest.Files.Any(file => file.Key == "101:11" && file.Version?.StrongETag == "\"v1\"") &&
            savedManifest.Files.Any(file => file.Key == "101:12" && file.Version?.StrongETag == "\"v1\""),
            "Successful downloads persist strong ETags with their local byte baselines.");

        int transferCount = _fixture.Transfers.Count;
        await OpenCourseLibraryReviewAsync(4);
        await WaitLibraryInspectionAsync();
        await WaitLibraryStateAsync("101:11", "Current");
        int currentRow = await ReviewRowIdAsync("101:11");
        Check(await Eval<bool>($$"""
            (() => {
                const row = document.querySelector('.review-row[data-file="{{currentRow}}"]');
                const heading = $('reviewTableHeading');
                return heading.children.length === 4 && heading.lastElementChild.textContent === '本地状态' &&
                    row.children.length === 4 && row.lastElementChild.classList.contains('library-status-cell') &&
                    row.lastElementChild.querySelector('.library-status-detail').textContent === '与上次下载的版本相同' &&
                    localized(L('match.existingNoBaseline')) === '不覆盖';
            })()
            """), "The library still displays classification and local status, with plain version and overwrite copy.");
        Check(await Eval<bool>("document.getElementById('chooseLocation').disabled && " +
            "[...state.review.files.values()].every(file => !file.checked || !['Missing','Unconfigured'].includes(file.libraryStatus?.status))"),
            "A second review cannot select files that are already present in the library.");
        Check(_fixture.Transfers.Count == transferCount, "The second library round performs no body transfers.");

        byte[] remote12 = Encoding.UTF8.GetBytes("moodle-revision-2-file-12");
        _fixture.SetRemoteVersion(12, "\"v2\"", remote12);
        await WaitLibraryInspectionAsync();
        await Click("#libraryRefresh");
        await WaitLibraryStateAsync("101:12", "UpdateAvailable");
        Check(_fixture.Transfers.Count == transferCount, "ETag comparison uses metadata only before approval.");
        await Click("#libraryShowUpdates");
        await WaitJs("document.getElementById('reviewFilter').value === 'updates' && document.querySelectorAll('.review-row').length === 1 && " +
            "document.getElementById('libraryUpdateMessage').textContent === '1 份课件的远端版本信号变化。逐份确认，不自动覆盖。' && document.getElementById('chooseLocation').disabled",
            "visible update notice, filter and no automatic download");
        int row12 = await ReviewRowIdAsync("101:12");
        await Click(RowSelector(row12, ".library-status-actions button"));
        await Click(RowSelector(row12, ".library-status-actions button:last-child"));
        Check(await Eval<bool>("document.getElementById('chooseLocation').disabled") && _fixture.Transfers.Count == transferCount,
            "Deferring a detected update does not transfer a Moodle body.");
        await Click(RowSelector(row12, ".library-status-actions button"));
        await WaitJs("[...state.review.files.values()].some(file => file.key === '101:12' && file.updateMode === 'Replace')",
            "explicit backup-and-replace choice");
        await Click("#chooseLocation");
        await WaitNewLibraryDownloadAsync();
        Check(_fixture.Transfers.Count == transferCount + 1 && _fixture.Transfers.Last() == 12,
            "Only the approved updated file is transferred.");
        Check(File.ReadAllBytes(configuration.paths[MoodleFixture.Name(12)]).SequenceEqual(remote12),
            "The approved Moodle update replaces the target with the new response bytes.");
        string backupDirectory = Path.Combine(assignmentPath, ".moodle-versions");
        string backup = Directory.EnumerateFiles(backupDirectory).Single();
        Check(File.ReadAllBytes(backup).SequenceEqual(MoodleFixture.Bytes(12)),
            "The replaced original bytes are preserved in the version backup.");

        byte[] localEdit = Encoding.UTF8.GetBytes("local-only-edit-file-11");
        string file11Path = configuration.paths[MoodleFixture.Name(11)];
        File.WriteAllBytes(file11Path, localEdit);
        await OpenCourseLibraryReviewAsync(4);
        await WaitLibraryStateAsync("101:11", "LocalModified");
        int row11 = await ReviewRowIdAsync("101:11");
        Check(await Eval<bool>($"document.querySelector({Js(RowSelector(row11, ".library-status-cell"))}) " +
            "?.querySelectorAll('.library-status-actions button').length === 0"),
            "A local-only edit does not offer remote replacement or save-as.");

        byte[] remote11 = Encoding.UTF8.GetBytes("moodle-revision-2-file-11");
        _fixture.SetRemoteVersion(11, "\"v2\"", remote11);
        await WaitJs("!state.review.libraryStatus?.checking && !document.getElementById('libraryRefresh').disabled",
            "library refresh enabled before conflict check");
        await Click("#libraryRefresh");
        await WaitLibraryStateAsync("101:11", "Conflict");
        Check(await Eval<bool>($"(() => {{ const buttons = [...document.querySelector({Js(RowSelector(row11, ".library-status-cell"))})" +
            ".querySelectorAll('.library-status-actions button')]; return buttons.length === 1 && buttons[0].textContent === '另存副本'; })()"),
            "A remote/local conflict offers only the non-destructive save-as action.");
        Check(_fixture.Transfers.Count == transferCount + 1, "Conflict detection does not transfer a Moodle body.");
        await Click(RowSelector(row11, ".library-status-actions button"));
        await WaitJs("[...state.review.files.values()].some(file => file.key === '101:11' && file.updateMode === 'KeepBoth')",
            "explicit save-as choice for conflict");
        await Click("#chooseLocation");
        await WaitNewLibraryDownloadAsync();
        Check(_fixture.Transfers.Count == transferCount + 2 && _fixture.Transfers.Last() == 11,
            "Only the conflict's explicitly approved Moodle copy is transferred.");
        string savedCopy = Path.Combine(customPath, Path.GetFileNameWithoutExtension(MoodleFixture.Name(11)) +
            " (Moodle新版)" + Path.GetExtension(MoodleFixture.Name(11)));
        Check(File.ReadAllBytes(file11Path).SequenceEqual(localEdit) && File.ReadAllBytes(savedCopy).SequenceEqual(remote11),
            "Save-as preserves the edited local bytes and writes the remote bytes to a separate file.");

    }

    private async Task VerifyLibraryRestartAsync(string defaultRoot, string assignmentPath, string customPath)
    {
        int transferCount = _fixture.Transfers.Count;
        await WaitForCourse101();
        await Click("#organizeCourse");
        await WaitJs("!document.getElementById('reviewView').hidden && !state.review.scanning && state.review.files.size === 4",
            "review after a fresh WebView profile");
        await WaitLibraryInspectionAsync();
        string customId = await CustomCategoryIdAsync(LibraryCustomCategory);
        Check(await Eval<bool>($"state.review.libraryPersistent && " +
            $"state.review.libraryCourses.find(course => course.courseId === 101).rootDirectory === {Js(defaultRoot)} && " +
            $"state.review.libraryCourses.find(course => course.courseId === 101).categories.some(category => " +
            $"category.id === 'Assignment' && category.directory === {Js(assignmentPath)} && category.effectiveDirectory === {Js(assignmentPath)}) && " +
            $"state.review.libraryCourses.find(course => course.courseId === 101).categories.some(category => " +
            $"category.id === {Js(customId)} && category.name === {Js(LibraryCustomCategory)} && " +
            $"category.directory === {Js(customPath)} && category.effectiveDirectory === {Js(customPath)}) && " +
            $"[...state.review.files.values()].some(file => file.key === '101:11' && file.category === {Js(customId)} && file.manual)"),
            "A fresh WebView restores the account's course paths, custom category and manual classification.");
        Check(_fixture.Transfers.Count == transferCount, "Restart recovery checks saved state without downloading file bodies.");
    }

    private async Task VerifyLibraryAccountIsolationAsync()
    {
        int transferCount = _fixture.Transfers.Count;
        await WaitForCourse101();
        await Click("#organizeCourse");
        await WaitJs("!document.getElementById('reviewView').hidden && !state.review.scanning && state.review.files.size === 4",
            "other account course library review");
        Check(await Eval<bool>($"document.getElementById('accountName').textContent === 'fixture-second' && " +
            "state.review.libraryPersistent && " +
            "!state.review.libraryCourses.find(course => course.courseId === 101).rootDirectory && " +
            $"!state.review.libraryCourses.find(course => course.courseId === 101).categories.some(category => category.name === {Js(LibraryCustomCategory)} || category.directory) && " +
            "[...state.review.files.values()].some(file => file.key === '101:11' && file.category === 'Others' && !file.manual)"),
            "A separate account cannot see the first account's course paths, custom category, override or managed-file state.");
        Check(_fixture.Transfers.Count == transferCount, "Account isolation never downloads file bodies.");
    }

    private async Task OrganizeWhileLibraryScanRunsAsync(MoodleFixture fixture)
    {
        await WaitForCourse101();
        await Click("#organizeCourse");
        await fixture.MetadataStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await WaitJs("state.review?.scanning && state.review.files.size > 4 && " +
            "[...state.review.files.values()].some(file => file.key === '101:11' && !file.pendingMetadata)",
            "recognized files while the final metadata request is held");

        string scanLibrary = AccountPath("during-scan-uploads");
        Directory.CreateDirectory(scanLibrary);
        _testCatalogPicker = () => scanLibrary;
        await Click("#libraryPanel summary");
        await PickLibraryLocationAsync("默认文件夹");
        await WaitForLibraryPathAsync("rootDirectory", scanLibrary);
        await WaitLibraryInspectionAsync();
        await Change("#reviewFilter", "pending");
        int row11 = await ReviewRowIdAsync("101:11");
        await WaitJs($"state.review.scanning && document.querySelector({Js(RowSelector(row11, ".file-button"))}) && " +
            "document.getElementById('reviewFilter').value === 'pending'", "filtering recognized files during scan");
        Check(await Eval<bool>($"document.querySelector('#check-{row11}').checked && !document.querySelector('#check-{row11}').disabled && document.getElementById('chooseLocation').disabled"),
            "A recognized missing file can be unchecked while the scan is still held, without allowing premature download.");
        await Click($"#check-{row11}");
        await Click(RowSelector(row11, ".file-button"));
        await ClickCategoryAsync("#folderAssignment");
        await WaitJs("state.review.scanning && state.review.undo && " +
            "[...state.review.files.values()].some(file => file.key === '101:11' && file.category === 'Assignment' && file.manual)",
            "moving a recognized file during scan");
        await Change("#reviewFilter", "Assignment");
        await WaitJs($"state.review.scanning && document.querySelector({Js(RowSelector(row11, ".file-button"))})",
            "filtering the moved file during scan");
        await Click("#undoMove");
        await WaitJs("state.review.scanning && !state.review.undo && " +
            "[...state.review.files.values()].some(file => file.key === '101:11' && file.category === 'Others' && !file.manual) && " +
            $"!document.querySelector({Js(RowSelector(row11, ".file-button"))})", "undoing the move during scan");
        await Change("#reviewFilter", "pending");
        await WaitJs($"state.review.scanning && document.querySelector({Js(RowSelector(row11, ".file-button"))})",
            "restored filter after undo during scan");

        fixture.ReleaseMetadata.TrySetResult();
        await WaitJs("!state.review.scanning && !state.review.error && state.review.files.size === 10",
            "slow metadata scan completion");
        await WaitLibraryInspectionAsync();
        Check(await Eval<bool>($"!document.querySelector('#check-{row11}').checked && document.getElementById('reviewFilter').value === 'pending'"),
            "The final metadata batch preserves the active filter and the user's scan-time checkbox choice.");
        Check(fixture.Metadata.Contains(46) && fixture.Transfers.IsEmpty,
            "The held metadata request completed after the UI operations, with no file-body transfer.");
    }

    private async Task OpenCourseLibraryReviewAsync(int fileCount)
    {
        await Click("#navCourses");
        await WaitForCourse101();
        await Click("#organizeCourse");
        await WaitJs($"!document.getElementById('reviewView').hidden && !state.review.scanning && state.review.files.size === {fileCount}",
            "reopened course library review");
        await WaitLibraryInspectionAsync();
    }

    private Task WaitNewLibraryDownloadAsync() => WaitJs("state.view === 'downloads' && !state.review && " +
        "state.download?.status === 'complete' && document.getElementById('downloadStatus')?.textContent === '下载完成'",
        "new library download result");

    private Task WaitLibraryInspectionAsync() => WaitJs("state.review.libraryStatus && !state.review.libraryStatus.checking && " +
        "[...state.review.files.values()].every(file => file.pendingMetadata || file.libraryStatus)", "library inspection completion");

    // Metadata can replace a provisional row ID between two WebView messages.
    private Task WaitLibraryStateAsync(string key, string status) => WaitJs($$"""
        (() => {
            if (!state.review || state.review.libraryStatus?.checking) return false;
            const file = [...state.review.files.values()].find(f => f.key === {{Js(key)}} && !f.pendingMetadata);
            return file && document.querySelector(`.review-row[data-file='${file.id}'] .library-status-cell`)?.dataset.status === {{Js(status)}};
        })()
        """, $"{key} library state {status}");

    private Task<int> ReviewRowIdAsync(string key) => Eval<int>(
        $"[...state.review.files.values()].find(file => file.key === {Js(key)})?.id || 0");

    private Task<string> CustomCategoryIdAsync(string name) => Eval<string>(
        $"state.review.libraryCourses.find(course => course.courseId === 101).categories.find(category => category.name === {Js(name)}).id");

    private async Task MoveFileToCategoryAsync(string key, string categoryId)
    {
        int row = await ReviewRowIdAsync(key);
        Check(row > 0, "Review file not found for category move: " + key);
        await Click(RowSelector(row, ".file-button"));
        await ClickCategoryFolderAsync(101, categoryId);
        await WaitJs($"!pendingCategory && [...state.review.files.values()].some(file => file.key === {Js(key)} && " +
            $"String(file.category) === {Js(categoryId)} && file.manual)", "manual category assignment " + key);
    }

    private async Task ClickCategoryFolderAsync(long courseId, string categoryId)
    {
        bool clicked = await Eval<bool>($$"""
            (() => {
                const category = {{Js(categoryId)}};
                const key = categories.has(category) ? category : categoryFilterKey({{courseId}}, category);
                const folder = [...document.querySelectorAll('button[data-drop-category]')]
                    .find(node => node.dataset.dropCategory === key);
                if (!folder || folder.disabled) return false;
                folder.click();
                return true;
            })()
            """);
        Check(clicked, "Category folder unavailable: " + categoryId);
    }

    private async Task PickLibraryLocationAsync(string categoryName)
    {
        bool clicked = await Eval<bool>($$"""
            (() => {
                const row = [...document.querySelectorAll('.library-location-row')]
                    .find(node => node.querySelector('.library-location-name strong')?.textContent === {{Js(categoryName)}});
                const pick = row?.querySelector('.library-location-actions button:not(.link-button)');
                if (!pick || pick.disabled) return false;
                pick.click();
                return true;
            })()
            """);
        Check(clicked, "Library location control unavailable: " + categoryName);
    }

    private Task WaitForLibraryPathAsync(string property, string path) => WaitJs(
        $"!state.picking && state.review.libraryCourses.find(course => course.courseId === 101)?.{property} === {Js(path)}",
        "saved course default path");

    private Task WaitForCategoryPathAsync(string name, string path) => WaitJs(
        $"!state.picking && state.review.libraryCourses.find(course => course.courseId === 101)?.categories.some(category => " +
        $"category.name === {Js(name)} && category.directory === {Js(path)} && category.effectiveDirectory === {Js(path)})",
        "saved direct category path " + name);

    private async Task SelectOnlyMissingFilesAsync()
    {
        await WaitLibraryInspectionAsync();
        await Eval<bool>("""
            (() => {
                for (const file of state.review.files.values()) {
                    const checkbox = document.getElementById(`check-${file.id}`);
                    const shouldCheck = file.libraryStatus?.status === 'Missing';
                    if (checkbox && checkbox.checked !== shouldCheck) checkbox.click();
                }
                return true;
            })()
            """);
    }

    private async Task ClickCategoryFilterAsync(long courseId, string categoryId)
    {
        bool clicked = await Eval<bool>($$"""
            (() => {
                const category = {{Js(categoryId)}};
                const key = categories.has(category) ? category : categoryFilterKey({{courseId}}, category);
                const chip = [...document.querySelectorAll('.review-filter-chip')]
                    .find(node => node.dataset.filter === key);
                if (!chip) return false;
                chip.click();
                return true;
            })()
            """);
        Check(clicked, "Custom category filter unavailable: " + categoryId);
    }

    private static int FileId(string fileName) => fileName switch
    {
        _ when fileName == MoodleFixture.LongFileName => 11,
        "Lecture 2.pdf" => 12,
        "Lab 7.pdf" => 131,
        "Week 8.zip" => 132,
        _ => throw new InvalidOperationException("Unexpected fixture filename: " + fileName)
    };

    private sealed record LibraryConfigurationView(Dictionary<string, string> paths, string customId);
}

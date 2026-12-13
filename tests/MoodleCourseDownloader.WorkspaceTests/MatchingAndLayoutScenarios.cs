using System.Text.Json;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    private const int Part2 = 753346, Part3 = 753345, Tutorial4 = 752435;
    private static readonly byte[] MatchingPdf = "%PDF-1.6\nmatching fixture"u8.ToArray();
    private static readonly byte[] AnnotatedPdf = "%PDF-1.6\nlocal annotated copy"u8.ToArray();

    internal async Task RunMatchingAndLayoutScenariosAsync()
    {
        string root = AccountPath("matching-scenarios");
        var fixture = new MoodleFixture { MatchingCourse = true };
        var store = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        store.Add("fixture-first", "fixture-first-pass");
        var first = store.Load().DefaultAccount!;
        var library = new CourseLibraryStore(Path.Combine(root, "library"));
        var state = new CourseLibraryState(persist: snapshot => library.Save(first, snapshot));
        string coursePath = Path.Combine(root, "configured-course", new string('L', 90));
        string tutorialPath = Path.Combine(root, "tutorial-direct", new string('T', 83));
        string lecturePath = Path.Combine(coursePath, "Lecture");
        Check(state.SetRoot(101, coursePath) && state.SetCategoryDirectory(101, "Tutorial", tutorialPath), "Save independent test locations.");
        Directory.CreateDirectory(lecturePath);
        Directory.CreateDirectory(tutorialPath);
        string part1 = Path.Combine(lecturePath, MoodleFixture.Name(751067));
        string part2 = Path.Combine(lecturePath, MoodleFixture.Name(Part2).Replace("  ", " ", StringComparison.Ordinal));
        string part3 = Path.Combine(lecturePath, MoodleFixture.Name(Part3).Replace("  ", " ", StringComparison.Ordinal));
        string tutorial = Path.Combine(tutorialPath, "CST207 Tutorial 4.pdf");
        foreach (var (id, path) in new[] { (751067, part1), (Part2, part2), (Part3, part3), (Tutorial4, tutorial) })
        {
            fixture.SetRemoteVersion(id, "\"version-1\"", MatchingPdf);
            await File.WriteAllBytesAsync(path, id == Part3 ? AnnotatedPdf : MatchingPdf);
        }
        var timing = CatalogTestTiming with { Background = false };
        await RunCatalogWindowAsync(root, fixture, store, "matching-live", timing,
            test => test.MatchingAndIdleAsync(library, first, part2, part3, tutorial));

        fixture.Offline = true;
        fixture.Transfers.Clear();
        await RunCatalogWindowAsync(root, fixture, store, "matching-offline", timing, async test =>
        {
            await test.WaitForCourse101();
            await test.WaitJs("state.session.status === 'unavailable'", "offline without login");
            await test.Click("#navReview");
            await test.WaitLibraryStateAsync($"101:{Part2}", "NameVariant");
            Check(await test.Eval<bool>("!document.getElementById('navReview').hidden && state.view === 'review' && " +
                "document.getElementById('chooseLocation').disabled") && fixture.Transfers.IsEmpty,
                "Cold offline entry restores the current account's cached directory with no body transfer.");
            await test.Click("#navSettings");
            await test.WaitJs("document.getElementById('libraryContentPreference').checked", "persisted opt-in after restart");
            Console.WriteLine("PASS first sidebar click after offline restart opens cached review; opt-in persists but no body is read offline");
        });

        fixture.Offline = false;
        fixture.EmptyCourses = true;
        await RunCatalogWindowAsync(root, fixture, store, "matching-empty", timing, async test =>
        {
            // The navigation URI can be set before the workspace script has loaded.
            await test.WaitJs("typeof state !== 'undefined' && state.session.status === 'empty'", "authenticated empty course list");
            await test.Click("#navReview");
            Check(await test.Eval<bool>("!document.getElementById('navReview').hidden && !document.getElementById('reviewEmpty').hidden && " +
                "document.getElementById('reviewWorkspace').hidden && !$('reviewEmptyMessage') && !$('reviewRefreshCourses').disabled && !$('reviewSelectCourse').disabled"),
                "The sidebar entry offers explicit refresh and course actions without duplicating them in prose.");
            Console.WriteLine("PASS organizer entry stays visible for an empty account with refresh and course actions");
        });
        Console.WriteLine("3/3 matching, idle verification, responsive layout and sidebar WebView2 scenarios passed.");
    }

    private async Task MatchingAndIdleAsync(CourseLibraryStore library, SavedMoodleAccount account, string part2, string part3, string tutorial)
    {
        await WaitForCourse101();
        Check(await Eval<bool>("!document.getElementById('navReview').hidden && !state.review"), "Sidebar entry is visible before preparing any review.");
        await Click("#navReview");
        await WaitLibraryStateAsync($"101:{Part2}", "NameVariant");
        await WaitLibraryStateAsync($"101:{Part3}", "NameVariant");
        await WaitLibraryStateAsync($"101:{Tutorial4}", "NameVariant");
        await WaitLibraryStateAsync("101:751067", "ExistingUnknown");
        await Click("#navSettings");
        await WaitJs("!!document.querySelector('.account-entry') && !document.getElementById('libraryContentPreference').checked", "background verification defaults off");
        await Click("#navReview");
        await Click("#libraryPanel summary");

        var paths = new[] { part2, part3, tutorial };
        Check(await Eval<bool>($$"""
            [...state.review.files.values()].filter(f => f.libraryStatus?.status === 'NameVariant').every(f =>
                {{JsonSerializer.Serialize(paths)}}.includes(f.libraryStatus.path) && !document.getElementById(`check-${f.id}`).checked &&
                document.getElementById(`check-${f.id}`).disabled && document.querySelector(`[data-file="${f.id}"] .library-status-cell`)?.textContent.includes('内容未核对'))
            """), "Real candidate paths are visible; none can be checked for download.");
        await VerifyResponsiveWorkspaceAsync();
        int row = await ReviewRowIdAsync($"101:{Part2}");
        await RightClickReviewRowAsync(row);
        await ChooseReviewPreviewWithMouseAsync();
        await CheckPreviewDialogAsync("本地课件", MatchingPdf);
        Check(_fixture.Transfers.IsEmpty, "Default opt-out and local preview both use zero body requests.");
        var before = library.Load(account)!;
        Check(before.Files.All(file => file.Sha256 is null) && before.Files.All(file => file.Key != $"101:{Part2}"), "Filename guesses are not persisted.");

        // A held background body must yield to a foreground preview; the next candidate cannot overlap it.
        var previewGate = _fixture.HoldNextBody(Part2);
        await SetIdleVerificationAsync(true);
        await previewGate.Started.Task.WaitAsync(TimeSpan.FromSeconds(7));
        Check(_fixture.Transfers.SequenceEqual([Part2]), "Verification is serial and only targets names that differ.");
        await RightClickReviewRowAsync(row);
        await ChooseReviewPreviewWithMouseAsync();
        await previewGate.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(7));
        await CheckPreviewDialogAsync("本地课件", MatchingPdf);
        await WaitContentAsync(Part3, "Different");
        await WaitContentAsync(Tutorial4, "Same");
        await WaitContentAsync(Part2, "Cancelled");
        Check(_fixture.Transfers.SequenceEqual([Part2, Part3, Tutorial4]), "Cancelled work is not automatically repeated.");
        Check(library.Load(account)!.Files.SequenceEqual(before.Files) && paths.All(File.Exists) &&
            (await File.ReadAllBytesAsync(part3)).SequenceEqual(AnnotatedPdf) && !Directory.EnumerateFiles(Path.GetDirectoryName(part3)!).Any(file => Path.GetFileName(file).StartsWith('.')),
            "Read-only verification leaves the annotated file and download baselines untouched.");

        var leaveGate = _fixture.HoldNextBody(Part2);
        await Click("#libraryRefresh");
        await leaveGate.Started.Task.WaitAsync(TimeSpan.FromSeconds(7));
        await Click("#navCourses");
        await leaveGate.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(7));
        int requests = _fixture.Transfers.Count;
        await Task.Delay(350);
        Check(_fixture.Transfers.Count == requests, "No verification is sent while another view is open.");
        await Click("#navReview");
        await WaitContentAsync(Tutorial4, "Same");

        var disableGate = _fixture.HoldNextBody(Part2);
        await Click("#libraryRefresh");
        await disableGate.Started.Task.WaitAsync(TimeSpan.FromSeconds(7));
        // Toggle a preference message directly here to test the off command independently of leaving the view.
        await Eval<bool>("send('libraryContentPreference', {enabled: false}); true;");
        await disableGate.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(7));
        requests = _fixture.Transfers.Count;
        await Task.Delay(350);
        Check(_fixture.Transfers.Count == requests, "Disabled setting stops the run and its queue.");
        await SetIdleVerificationAsync(true);
        await WaitContentAsync(Tutorial4, "Same");

        // Failure is sticky even when revisiting the same organizer; local bytes are still present.
        _fixture.FailBodyFor = Part2;
        _fixture.FailBodyStatus = 404;
        await Click("#libraryRefresh");
        await WaitContentAsync(Part2, "Unavailable");
        await WaitContentAsync(Tutorial4, "Same");
        requests = _fixture.Transfers.Count;
        await Click("#navCourses");
        await Click("#navReview");
        await Task.Delay(350);
        Check(_fixture.Transfers.Count == requests, "A failure on the same local/remote state is not automatically retried.");
        _fixture.FailBodyFor = 0;
        await Click("#libraryRefresh");
        await WaitContentAsync(Part2, "Same");
        await WaitContentAsync(Part3, "Different");
        await WaitContentAsync(Tutorial4, "Same");

        // Local byte changes and new remote HEAD evidence invalidate the cached comparison independently.
        await File.WriteAllBytesAsync(part2, AnnotatedPdf);
        await WaitContentAsync(Part2, "Different");
        _fixture.SetRemoteVersion(Tutorial4, "\"version-2\"", AnnotatedPdf);
        // Reopening the same organized course refreshes versions without clearing the attempt cache.
        await Click("#navCourses");
        await Click("#organizeCourse");
        await WaitContentAsync(Tutorial4, "Different");
        Check(library.Load(account)!.Files.SequenceEqual(before.Files) && (await File.ReadAllBytesAsync(tutorial)).SequenceEqual(MatchingPdf),
            "Neither transition creates a download baseline or touches the seeded file.");

        await Click("#libraryShowUpdates");
        int part3Row = await ReviewRowIdAsync($"101:{Part3}");
        Check(await Eval<bool>($$"""
            [...document.querySelectorAll({{Js(RowSelector(part3Row, ".library-status-actions button"))}})].map(x => x.textContent).join('') === '另存 Moodle 副本'
            """), "Verified difference affords no replacement action.");
        await Click(RowSelector(part3Row, ".library-status-actions button"));
        requests = _fixture.Transfers.Count;
        await Eval<bool>("for (const f of state.review.files.values()) if (f.key !== '101:753345') f.checked = false; renderReview(); true;");
        await Click("#chooseLocation");
        await WaitNewLibraryDownloadAsync();
        string copy = Path.Combine(Path.GetDirectoryName(part3)!, Path.GetFileNameWithoutExtension(MoodleFixture.Name(Part3)) + " (Moodle新版).pdf");
        Check(_fixture.Transfers.Count == requests + 1 && _fixture.Transfers.Last() == Part3 &&
            (await File.ReadAllBytesAsync(copy)).SequenceEqual(MatchingPdf) && (await File.ReadAllBytesAsync(part3)).SequenceEqual(AnnotatedPdf) &&
            await Eval<bool>("!document.getElementById('navReview').hidden && !state.review"),
            "Only the explicitly selected copy is downloaded; the annotated original and permanent sidebar are preserved.");
        Console.WriteLine("PASS first click, real aliases & local preview, zero requests when off, serial compare, foreground/leave/disable cancellation, failed-read retry, invalidation, and explicit copy without overwrite");
    }

    private Task WaitContentAsync(int file, string result) => WaitJs(
        $"[...(state.review?.files.values() || [])].some(f => f.key === '101:{file}' && f.libraryStatus?.contentCheck === {Js(result)})",
        $"file {file} content check = {result}");

    private async Task SetIdleVerificationAsync(bool enabled)
    {
        await Click("#navSettings");
        string value = enabled ? "true" : "false";
        // Await the actual host settings message so a previous checkbox value cannot satisfy the wait.
        await Eval<bool>($$"""
            (() => {
                window.testVerificationSaved = false;
                chrome.webview.addEventListener('message', function verifyPreference(e) {
                    if (e.data.type === 'settings' && e.data.data.checkLikelyExistingFiles === {{value}} && e.data.data.message) {
                        window.testVerificationSaved = true;
                        chrome.webview.removeEventListener('message', verifyPreference);
                    }
                });
                const box = document.getElementById('libraryContentPreference');
                box.checked = {{value}};
                box.dispatchEvent(new Event('change', {bubbles:true}));
                return true;
            })()
            """);
        await WaitJs("window.testVerificationSaved", "verification preference written");
        await Click("#navReview");
    }

    private async Task VerifyResponsiveWorkspaceAsync()
    {
        var originalSize = Form.ClientSize;
        double originalZoom = _browser.ZoomFactor;
        bool emulated = false;
        try
        {
            foreach (var (width, height, zoom) in new[] { (2000, 1000, 1d), (1260, 800, 1.25), (1040, 610, 1.5), (700, 510, 2d) })
            {
                double scale = Form.DeviceDpi / 96d;
                var requested = new Size((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale));
                Form.ClientSize = requested;
                _browser.ZoomFactor = zoom;
                // Native window limits vary by monitor and can clip the WebView even when
                // ClientSize reports the requested size. Make the wide CSS layout independent of them.
                if (width >= 1800)
                {
                    await CdpAsync("Emulation.setDeviceMetricsOverride", new { width, height, deviceScaleFactor = scale, mobile = false });
                    emulated = true;
                }
                await WaitJs($"Math.abs(window.innerWidth - {width / zoom:0.##}) < 12", $"resized viewport at {zoom:P0}");
                await Click("#navCourses");
                Check(await Eval<bool>("document.documentElement.scrollWidth <= innerWidth && " +
                    "Math.abs(document.getElementById('coursesView').getBoundingClientRect().width - " +
                    "(document.querySelector('.main').clientWidth - parseFloat(getComputedStyle(document.querySelector('.main')).paddingLeft) - " +
                    "parseFloat(getComputedStyle(document.querySelector('.main')).paddingRight))) < 3"), "The course page fills the available work area.");
                if (width >= 1800) Check(await Eval<bool>("document.querySelector('.course-list').offsetWidth <= 310 && " +
                    "document.querySelector('.course-detail').offsetWidth > 1300"), "Wide screen keeps the course rail compact and assigns space to course details.");
                await Click("#navReview");
                Check(await Eval<bool>("state.review && document.documentElement.scrollWidth <= innerWidth && " +
                    "document.getElementById('reviewList').scrollWidth <= document.getElementById('reviewList').clientWidth + 1 && " +
                    "Math.abs(document.getElementById('reviewView').getBoundingClientRect().width - " +
                    "(document.querySelector('.main').clientWidth - parseFloat(getComputedStyle(document.querySelector('.main')).paddingLeft) - " +
                    "parseFloat(getComputedStyle(document.querySelector('.main')).paddingRight))) < 3"),
                    "Review filenames and paths fit without a horizontal scrollbar.");
                await VerifyReviewDockAsync();
                Console.WriteLine($"  WebView2 layout {zoom:P0}: " + await Eval<string>("`${innerWidth}x${innerHeight} CSS px, no horizontal overflow`") +
                    (emulated ? " (wide viewport emulated)" : ""));
                if (zoom == 2d)
                {
                    await VerifyShortNavigationAsync();
                    await Click("#navSettings");
                    await SetInterfaceLanguageAsync(UiStrings.English);
                    await Click("#navReview");
                    await VerifyReviewDockAsync();
                    await VerifyShortNavigationAsync();
                    await Click("#navSettings");
                    await SetInterfaceLanguageAsync(UiStrings.Chinese);
                    await Click("#navReview");
                    Console.WriteLine("PASS at 200%: the download dock stays fixed and all five compact navigation entries are keyboard-reachable in Chinese and English.");
                }
                if (emulated)
                {
                    await CdpAsync("Emulation.clearDeviceMetricsOverride", new { });
                    emulated = false;
                }
            }
        }
        finally
        {
            if (emulated) await CdpAsync("Emulation.clearDeviceMetricsOverride", new { });
            _browser.ZoomFactor = originalZoom;
            Form.ClientSize = originalSize;
        }
    }

    private async Task VerifyReviewDockAsync() => Check(await Eval<bool>("""
        (() => {
            const list = document.getElementById('reviewList');
            const scroll = document.getElementById('reviewScroll');
            const button = document.getElementById('chooseLocation');
            const before = button.getBoundingClientRect();
            const last = list.querySelector('.review-row:last-child');
            last.scrollIntoView({block:'end', behavior:'instant'});
            const a = last.getBoundingClientRect(), b = button.getBoundingClientRect();
            return !scroll.contains(button) && before.top === b.top && a.bottom <= scroll.getBoundingClientRect().bottom + 1 &&
                a.bottom <= b.top && b.bottom <= innerHeight + 1 && b.right <= innerWidth &&
                button.contains(document.elementFromPoint(b.x + b.width / 2, b.y + b.height / 2));
        })()
        """), "The download action is fixed while the last review row can be scrolled into view.");

    private async Task VerifyShortNavigationAsync()
    {
        Check(await Eval<bool>("""
            (() => {
                const nav = document.querySelector('.navigation');
                const buttons = [...nav.querySelectorAll('button')];
                if (buttons.length !== 5 || getComputedStyle(nav).flexWrap !== 'nowrap' ||
                    document.documentElement.scrollWidth > innerWidth) return false;
                const top = buttons[0].getBoundingClientRect().top;
                if (!buttons.every(b => !b.hidden && Math.abs(b.getBoundingClientRect().top - top) < 1)) return false;
                nav.scrollLeft = 0;
                buttons[0].focus({preventScroll: true});
                return document.activeElement === buttons[0];
            })()
            """), "Navigation stays on one row without putting a horizontal scrollbar on the page.");

        Task WaitForVisibleFocus(string id) => WaitJs($$"""
                (() => {
                    const button = $({{Js(id)}});
                    if (document.activeElement !== button) return false;
                    const r = button.getBoundingClientRect();
                    const nav = button.parentElement.getBoundingClientRect();
                    return r.left >= nav.left - 1 && r.right <= nav.right + 1 &&
                        button.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2));
                })()
                """, "keyboard focus scrolls the compact navigation to " + id);
        await WaitForVisibleFocus("navCourses");
        foreach (string id in new[] { "navReview", "navDeepOrganize", "navDownloads", "navSettings" })
        {
            await KeyAsync("Tab", 9);
            await WaitForVisibleFocus(id);
        }
        foreach (string id in new[] { "navDownloads", "navDeepOrganize" })
        {
            await KeyAsync("Tab", 9, modifiers: 8);
            await WaitForVisibleFocus(id);
        }
        await KeyAsync("Enter", 13);
        await WaitJs("state.view === 'deep' && !$('deepOrganizeView').hidden", "launch Deep Organize from the compact navigation with Enter");
    }
}

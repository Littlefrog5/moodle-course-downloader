using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    private async Task CheckWorkspacePolishAsync()
    {
        await WaitForCourse101();
        var response = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Inspect(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
        {
            if (args.Request.Uri.EndsWith("/Moodly.svg?unlisted", StringComparison.Ordinal))
                response.TrySetResult(args.Response.StatusCode);
        }
        _browser.CoreWebView2.WebResourceResponseReceived += Inspect;
        try
        {
            await Eval<bool>("new Image().src = 'Moodly.svg?unlisted'; true;");
            int status = await response.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Console.WriteLine($"Unlisted SVG response: {status}");
            Check(status == 403, "Unlisted SVG requests remain forbidden.");
        }
        finally { _browser.CoreWebView2.WebResourceResponseReceived -= Inspect; }
        await Click("#organizeCourse");
        await WaitForReview(4);
        await MarkDeepFixtureAsync("Lecture 2.pdf", "first course scope fixture");
        await OpenDeepPageAsync();
        Check(await Eval<bool>("$('deepCourseSelect')?.value === '101' && currentDeepCourse()?.id === 101 && !$('deepCandidateRows').hidden"),
            "Course A has visible candidates and a course selector.");

        int directories = _fixture.Directories.Count;
        int metadata = _fixture.Metadata.Count;
        await Change("#deepCourseSelect", "102");
        await WaitJs("state.view === 'deep' && !currentDeepCourse() && !$('deepOpenCandidateCourse').hidden && !$('deepOpenCandidateCourse').disabled",
            "an uncached course offers explicit load");
        await Change("#deepCourseSelect", "101");
        await WaitJs("currentDeepCourse()?.id === 101 && !$('deepCandidateRows').hidden", "cached A remains immediately available");
        Check(_fixture.Directories.Count == directories && _fixture.Metadata.Count == metadata && _fixture.Transfers.IsEmpty,
            "Switching to an uncached course does not contact Moodle.");

        await Click("#navCourses");
        await Click(".course-entry[data-course='102']");
        await WaitJs("state.courseId === 102 && !!document.querySelector('[data-activity=\"21\"]')", "home course B directory");
        directories = _fixture.Directories.Count;
        metadata = _fixture.Metadata.Count;
        await OpenDeepPageAsync();
        await WaitJs("$('deepCourseSelect').value === '102' && currentDeepCourse()?.missing === 1 && !$('deepMissing').hidden && " +
            "!$('deepOpenCandidateCourse').hidden && !$('deepOpenCandidateCourse').disabled",
            "B shows an explicit load action for its partial cache");
        Check(await Eval<bool>("currentDeepCourse()?.id !== 101 && $('deepCandidateRows').hidden && $('deepCreate').disabled"),
            "Opening Deep Organize from home course B must not display the retained organizer for course A.");
        Check(_fixture.Directories.Count == directories && _fixture.Metadata.Count == metadata && _fixture.Transfers.IsEmpty,
            "Entering Deep Organize does not open a catalog or download materials.");

        await Click("#deepOpenCandidateCourse");
        await WaitJs("state.view === 'deep' && currentDeepCourse()?.id === 102 && !state.review.scanning && state.review.files.size === 1 && $('deepOpenCandidateCourse').hidden",
            "explicit in-page load completes for B");
        Check(_fixture.Directories.Count == directories && _fixture.Metadata.Skip(metadata).SequenceEqual([21]) && _fixture.Transfers.IsEmpty,
            "Explicit load fetches only B's missing metadata, not a file body or another directory.");
        await Click("#deepBackToReview");
        await WaitForReview(1);
        Check(await Eval<bool>("$('reviewCourseSwitch').value === '102'"), "The explicit shortcut opens course B, not A.");
        await MarkDeepFixtureAsync("Lab 2.png", "second course scope fixture");
        await Click("#navCourses");
        await Click("#archiveSemester");
        await WaitJs("state.view === 'review' && state.review?.semester && !state.review.scanning", "semester organizer with two courses");
        await OpenDeepPageAsync();
        Check(await Eval<bool>("deep.list.courses.length === 2 && currentDeepCourse()?.id === 102 && " +
            "$('deepCandidateRows').children.length === 1 && $('deepCandidateRows').firstElementChild.dataset.deepKey.startsWith('102:') && " +
            "$('deepCourseSelect').value === '102'"),
            "A semester snapshot can contain A and B, but the candidates and visible course name remain B-only.");
        directories = _fixture.Directories.Count;
        metadata = _fixture.Metadata.Count;
        await Change("#deepCourseSelect", "101");
        Check(await Eval<bool>("state.view === 'deep' && currentDeepCourse()?.id === 101 && !$('deepCandidateRows').hidden && " +
            "[...$('deepCandidateRows').children].every(row => row.dataset.deepKey.startsWith('101:'))"),
            "The in-page selector changes only the candidate scope in a two-course snapshot.");
        await Change("#deepCourseSelect", "102");
        Check(_fixture.Directories.Count == directories && _fixture.Metadata.Count == metadata && _fixture.Transfers.IsEmpty,
            "Switching a prepared course in Deep Organize performs no network reads.");
        await Click("#deepBackToReview");

        await Change("#reviewCourseSwitch", "101");
        await WaitForReview(4);
        await OpenDeepPageAsync();
        Check(await Eval<bool>("state.courseId === 102 && currentDeepCourse()?.id === 101 && " +
            "$('deepCourseSelect').value === '101' && " +
            "$('deepCandidateRows').children.length > 0 && [...$('deepCandidateRows').children].every(r => r.dataset.deepKey.startsWith('101:'))"),
            "A confirmed organizer selection of A wins even though the home selection is still B.");
        await Click("#navSettings");
        await OpenDeepPageAsync();
        Check(await Eval<bool>("currentDeepCourse()?.id === 101"), "Visiting settings does not change the last confirmed course.");
        await CapturePolishAsync("deep-course.png");

        await Click("#deepBackToReview");
        await Eval<bool>("""
            window.polishHeld = [];
            window.polishReview = handlers.review;
            handlers.review = data => {
                if (window.polishHeld[0]?.id === data.id || (data.open && data.organizerRequestId === state.organizerRequest?.id))
                    window.polishHeld.push(data);
                else window.polishReview(data);
            };
            true;
            """);
        await Change("#reviewCourseSwitch", "102");
        await WaitJs("window.polishHeld.length && $('reviewWorkspace').inert && state.review.courses[0].id === 101", "held native organizer reply for B");
        await OpenDeepPageAsync();
        Check(await Eval<bool>("$('deepCourseSelect').value === '102' && " +
            "currentDeepCourse()?.id !== 101 && [...$('deepCandidateRows').children].every(r => r.dataset.deepKey.startsWith('102:'))"),
            "Leaving the organizer during an explicit switch must not show the inert previous course A.");
        await Eval<bool>("handlers.review = window.polishReview; window.polishHeld.forEach(handlers.review); true;");
        await WaitJs("state.view === 'deep' && currentDeepCourse()?.id === 102 && !state.organizerRequest", "delayed B reply preserves Deep Organize and B scope");

        await Click("#navCourses");
        await Change("#yearFilter", "");
        await Click(".course-entry[data-course='103']");
        await Click("#archiveSemester");
        await WaitJs("state.view === 'review' && state.review?.semester && !state.review.scanning", "semester organizer excludes home course 103");
        await OpenDeepPageAsync();
        Check(await Eval<bool>("deep.list.courses.length === 2 && !currentDeepCourse() && $('deepCourseSelect').value === '' && " +
            "$('deepCandidateRows').hidden && $('deepOpenCandidateCourse').hidden"),
            "A semester organizer never silently picks another course when the previous course does not belong to it.");
        Console.WriteLine("PASS Deep Organize: cold/partial cache, explicit metadata-only load, warm A/B switching and delayed reply stay on the page");

        await CheckWorkspaceAlignmentAsync();
        await CheckAllPageMotionAsync();
    }

    private async Task CheckWorkspaceAlignmentAsync()
    {
        var originalSize = Form.ClientSize;
        double originalZoom = _browser.ZoomFactor;
        var failures = new List<string>();
        bool emulating = false;
        try
        {
            await CdpAsync("Emulation.setEmulatedMedia", new { features = new[] { new { name = "prefers-reduced-motion", value = "reduce" } } });
            await Click("#navCourses");
            await Click(".course-entry[data-course='101']");
            await WaitForCourse101();
            await Click("#organizeCourse");
            await WaitForReview(4);

            foreach (var (size, width, height, zoom) in new[] { ("desktop", 1240, 800, 1d), ("wide", 1800, 900, 1d), ("compact", 700, 510, 2d) })
            {
                if (emulating)
                {
                    await CdpAsync("Emulation.clearDeviceMetricsOverride", new { });
                    emulating = false;
                }
                double scale = Form.DeviceDpi / 96d;
                if (size != "wide") Form.ClientSize = new Size((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale));
                _browser.ZoomFactor = zoom;
                if (size == "wide")
                {
                    double deviceScaleFactor = await Eval<double>("devicePixelRatio");
                    await CdpAsync("Emulation.setDeviceMetricsOverride", new { width, height, deviceScaleFactor, mobile = false });
                    emulating = true;
                }
                await WaitJs($"Math.abs(innerWidth - {width / zoom:0}) < 12", $"{size} workspace viewport at {zoom:P0}");
                Check(await Eval<bool>("""
                    (() => {
                        const img = document.querySelector('img.brand-icon'), side = innerWidth <= 760 ? 26 : 36;
                        const style = getComputedStyle(img);
                        return img.complete && img.naturalWidth === 1024 && img.naturalHeight === 1024 &&
                            img.width === side && img.height === side && style.borderRadius === '0px' &&
                            style.backgroundColor === 'rgba(0, 0, 0, 0)' && img.getAttribute('src') === 'Moodly.svg';
                    })()
                    """), $"The approved SVG loads without a second tile at {size} size.");
                foreach (string language in new[] { UiStrings.Chinese, UiStrings.English })
                {
                    await Click("#navSettings");
                    if (language != await Eval<string>("document.documentElement.lang")) await SetInterfaceLanguageAsync(language);
                    foreach (string view in new[] { "courses", "review", "deep", "downloads", "settings" })
                    {
                        await Eval<bool>($"$(views.get({Js(view)})[1]).click(); true;");
                        if (view == "review") await WaitForReview(4);
                        if (view == "deep") await WaitJs("currentDeepCourse()?.id === 101 && !$('deepCreateActions').hidden", "visible Deep Organize actions");
                        if (view == "settings")
                        {
                            await WaitJs("$('preferenceTerm').options.length > 1 && $('previewApplications').children.length === 5", "all settings controls loaded");
                            if (size == "desktop" && language == UiStrings.Chinese)
                                await CapturePolishAsync("settings-entry-desktop.png");
                            Check(await Eval<bool>("['preferencesDisclosure', 'previewSettingsDisclosure'].every(id => $(id) instanceof HTMLDetailsElement && !$(id).open)"),
                                "Settings choices start in two collapsed disclosure sections.");
                            await RecordLayoutAsync(size, language, "settings-collapsed", failures);
                            await OpenSettingsDisclosuresByKeyboardAsync();
                            await Change("#preferenceMode", "Automatic");
                        }
                        if (view == "downloads") await ShowLayoutDownloadAsync(running: true);
                        await RecordLayoutAsync(size, language, view + (view == "downloads" ? "-running" : ""), failures);
                        if (view == "downloads")
                        {
                            await ShowLayoutDownloadAsync(running: false);
                            await RecordLayoutAsync(size, language, "downloads-complete", failures);
                        }

                        if (size == "desktop" && language == UiStrings.Chinese) await CapturePolishAsync($"{view}-desktop.png");
                        if (size == "compact" && language == UiStrings.English && view == "review")
                            await CapturePolishAsync("review-compact-en.png", "reviewTableHeading");
                        if (size == "compact" && language == UiStrings.English && view == "settings")
                        {
                            await CapturePolishAsync("settings-language-compact-en.png");
                            await CapturePolishAsync("settings-compact-en.png", "preferencesHeading");
                        }
                        if (view == "downloads") await Eval<bool>("state.download = null; renderDownload(); true;");
                    }

                    await Change("#preferenceMode", "FixedSemester");
                    await Change("#preferenceTerm", "");
                    Check(await Eval<bool>("$('savePreferences').disabled"), "Save requires an explicit semester in fixed mode.");
                    string term = await Eval<string>("$('preferenceTerm').options[1].value");
                    await Change("#preferenceTerm", term);
                    await Change("#preview-mode-PowerPoint", "Custom");
                    await RecordLayoutAsync(size, language, "settings-fixed", failures);
                    await Eval<bool>("$('preferenceMode').focus(); true;");
                    await KeyAsync("Tab", 9);
                    Check(await Eval<bool>("document.activeElement === $('preferenceTerm')"), "Tab reaches the specified semester from its mode.");
                    await KeyAsync("Tab", 9);
                    Check(await Eval<bool>("document.activeElement === $('savePreferences') && $('savePreferences').matches(':focus-visible')"), "Tab reaches Save after the semester with a visible focus state.");
                    if (size == "desktop" && language == UiStrings.Chinese)
                        await CapturePolishAsync("settings-fixed-desktop.png");
                    if (size == "compact" && language == UiStrings.English)
                        await CapturePolishAsync("settings-openers-compact-en.png", "previewSettingsHeading");
                    await Click("#preferencesSummary");
                    await Click("#previewSettingsSummary");
                    Check(await Eval<bool>("!$('preferencesDisclosure').open && !$('previewSettingsDisclosure').open && " +
                        $"$('preferenceTerm').value === {Js(term)} && $('preview-mode-PowerPoint').value === 'Custom'"),
                        "Collapsing keeps unsaved selections in place.");
                }
            }
            await Click("#preferencesSummary");
            await Change("#preferenceMode", "FixedSemester");
            string savedTerm = await Eval<string>("$('preferenceTerm').options[1].value");
            await Change("#preferenceTerm", savedTerm);
            await Click("#savePreferences");
            var store = new CoursePreferencesStore(AccountPath("preferences.json"));
            await WaitUntil(() => store.Load() is { Mode: StartupCourseFilterMode.FixedSemester, Semester: var term } && term == savedTerm,
                "the selected fixed semester is persisted");
            await WaitJs("$('accountNotice').textContent === localized(L('settings.filterSaved')) && $('preferencesDisclosure').open",
                "saving the semester keeps the disclosure open");
            await Change("#preferenceMode", "All");
            await Click("#savePreferences");
            await WaitUntil(() => store.Load().Mode == StartupCourseFilterMode.All,
                "startup filter is still saved from the unified panel");
            await SetInterfaceLanguageAsync(UiStrings.Chinese);
        }
        finally
        {
            if (emulating) await CdpAsync("Emulation.clearDeviceMetricsOverride", new { });
            _browser.ZoomFactor = originalZoom;
            Form.ClientSize = originalSize;
        }
        Check(failures.Count == 0, $"Workspace alignment ({failures.Count} failing cases): {string.Join("; ", failures)}");
        Console.WriteLine("PASS default-closed settings, keyboard and draft retention, and explicit semester save");
    }

    private async Task OpenSettingsDisclosuresByKeyboardAsync()
    {
        await Eval<bool>("$('preferencesSummary').focus(); true;");
        await KeyAsync("Tab", 9);
        Check(await Eval<bool>("document.activeElement === $('libraryContentPreference')"), "Tab skips collapsed semester fields.");
        await KeyAsync("Tab", 9);
        Check(await Eval<bool>("document.activeElement === $('previewSettingsSummary')"), "Tab reaches the next disclosure title.");
        await KeyAsync("Tab", 9);
        Check(await Eval<bool>("document.activeElement === $('packLogs')"), "Tab skips collapsed opener controls.");
        await KeyAsync("Tab", 9, 8);
        await KeyAsync(" ", 32);
        Check(await Eval<bool>("$('previewSettingsDisclosure').open && !$('preferencesDisclosure').open"), "Space expands only the focused opener settings.");
        await KeyAsync("Tab", 9);
        Check(await Eval<bool>("document.activeElement === $('preview-mode-Pdf')"), "The expanded opener select joins the Tab order.");
        await Eval<bool>("$('preferencesSummary').focus(); true;");
        await KeyAsync("Enter", 13);
        await KeyAsync("Tab", 9);
        Check(await Eval<bool>("$('preferencesDisclosure').open && $('previewSettingsDisclosure').open && document.activeElement === $('preferenceMode')"),
            "Enter independently expands the semester settings and makes its first select reachable.");
    }

    private Task ShowLayoutDownloadAsync(bool running) => Eval<bool>(running ? """
        state.download = { status: 'running', title: 'COMP101', progress: { completed: 2, total: 5, currentItem: 'Tutorial 2.pdf' } };
        renderDownload(); true;
        """ : """
        state.download = { status: 'complete', title: 'COMP101', savedCount: 24, libraryUnchangedCount: 5,
            destination: 'C:/Fixture/' + 'LongCourseFolder'.repeat(12), libraryDirectories: ['C:/Fixture/COMP101'] };
        renderDownload(); true;
        """);

    private async Task RecordLayoutAsync(string size, string language, string sample, List<string> failures)
    {
        var metrics = await Eval<JsonElement>("""
            (() => {
                const [panel, , heading] = views.get(state.view), main = $('mainContent');
                const q = (s, root = $(panel)) => root.querySelector(s);
                const rect = el => el.getBoundingClientRect();
                const near = (a, b) => Math.abs(a - b) < 1;
                const midY = el => (rect(el).top + rect(el).bottom) / 2;
                const fits = el => el.scrollWidth <= el.clientWidth + 1;
                const padding = el => parseFloat(getComputedStyle(el).paddingInlineStart);
                const wide = innerWidth > 760;
                const issues = [];
                function require(ok, name) { if (!ok) issues.push(name); }
                function same(a, b, label) {
                    if (!near(a, b)) issues.push(`${label} (${a.toFixed(2)} vs ${b.toFixed(2)})`);
                }
                function disjoint(elements, label) {
                    const boxes = elements.filter(el => el?.getClientRects().length).map(rect);
                    require(boxes.every((a, i) => boxes.slice(i + 1).every(b =>
                        a.right <= b.left + .5 || b.right <= a.left + .5 || a.bottom <= b.top + .5 || b.bottom <= a.top + .5)), label);
                }
                function paired(picker, action, group, name) {
                    const a = rect(picker), b = rect(action), gap = parseFloat(getComputedStyle(group).columnGap);
                    if (wide || a.width + b.width + gap <= rect(group).width + 1) {
                        same(a.bottom, b.bottom, name + ' shares an action row');
                        same(b.left - a.right, gap, name + ' sits next to action');
                        require(gap <= 12, name + ' has a compact gap');
                    } else require(a.bottom <= b.top + .5, name + ' wraps in reading order');
                }
                same(rect($(heading)).left, rect(main).left + main.clientLeft + padding(main), 'page title rail');
                require(fits(main) && fits($(panel)), 'horizontal overflow');
                if (state.view === 'courses') {
                    const year = rect($('yearFilter')), term = rect($('termFilter'));
                    same(year.width, term.width, 'course filter widths');
                    same(year.bottom, term.bottom, 'course filter bottoms');
                    require(year.right <= term.left, 'course filters overlap');
                } else if (state.view === 'review') {
                    const table = $('reviewTableHeading'), row = q('.review-row'), dock = rect($('reviewFooter'));
                    same(rect(q('.review-filter-region')).left, rect(table.firstElementChild).left, 'review filters and heading');
                    same(padding(table), padding(row), 'review heading and row inset');
                    const material = table.children[1];
                    same(rect(material).left + padding(material), rect(q('.file-name', row)).left, 'review heading and file name');
                    require(fits($('reviewScroll')) && fits($('reviewList')), 'review horizontal overflow');
                    require(dock.height > 0 && dock.top >= rect($('reviewScroll')).bottom - 1 && dock.bottom <= innerHeight + 1, 'fixed review dock');
                } else if (state.view === 'deep') {
                    const course = $('deepCourseSelect'), create = $('deepCreate');
                    if (wide) same(rect(course).right, rect(create).right, 'Deep Organize action rail');
                    else same(rect(course).left, rect($('deepCandidatesHeading')).left, 'compact Deep Organize picker');
                    disjoint(['deepSelectAll', 'deepClearSelection', 'deepSelectionCount', 'deepCreate'].map($), 'Deep Organize action overlap');
                } else if (state.view === 'downloads') {
                    const status = $('downloadStatus'), item = $('transferProgress') || q('.result-counts');
                    same(rect(status).left, rect(item).left, 'download status and result/progress');
                    require(fits(q('.download-layout')), 'download content overflow');
                    if (item.matches('.result-counts')) require(getComputedStyle(item).fontVariantNumeric.includes('tabular-nums'), 'download count numerals');
                } else {
                    const settings = q('.settings-panel.surface'), rows = [...settings.children];
                    const ids = ['languageHeading', 'accountHeading', 'preferencesHeading', 'libraryCheckHeading', 'previewSettingsHeading', 'agentSetupHeading', 'logsHeading'];
                    const headings = rows.map(row => row.querySelector('h2'));
                    require(!settings.querySelector('.surface, .diagnostics') && headings.length === ids.length &&
                        headings.every((h, i) => h?.id === ids[i]) && rows.at(-1).contains($('packLogs')), 'one settings panel with seven sections');
                    // CSS border widths snap to physical pixels at fractional display scaling.
                    const separator = Math.max(1, Math.floor(devicePixelRatio + 1e-6)) / devicePixelRatio;
                    const x = rect(headings[0]).left;
                    headings.forEach((h, i) => {
                        same(rect(h).left, x, h.id);
                        if (i) require(rect(h).top > rect(headings[i - 1]).bottom &&
                            Math.abs(parseFloat(getComputedStyle(rows[i]).borderTopWidth) - separator) < .01, 'settings section separation');
                    });
                    const mode = $('preferenceMode'), save = $('savePreferences'), locale = $('interfaceLanguage');
                    const term = $('preferenceTerm'), fixed = !$('preferenceTermField').hidden;
                    const preferences = $('preferencesDisclosure'), openers = $('previewSettingsDisclosure');
                    const form = $('preferencesForm'), list = $('previewApplications'), apps = [...list.children];
                    require(fits(settings) && apps.length === 5, 'settings controls stay within panel');
                    disjoint([headings[0], locale], 'language title and picker overlap');
                    disjoint(['agentSetupHeading', 'agentHarness', 'agentCopyConfig', 'agentCopyForAi'].map($), 'Agent settings controls overlap');
                    if (wide) {
                        same(rect(locale).right, rect($('accountAdd')).right, 'language picker right edge');
                        same(rect(locale).right, rect($('packLogs')).right, 'settings right edge');
                        same(midY(headings[0]), midY(locale), 'language title and picker');
                    } else {
                        same(rect(locale).left, x, 'compact language picker');
                        require(rect(headings[0]).bottom <= rect(locale).top, 'compact language picker below title');
                    }
                    require(preferences.open === openers.open, 'both settings groups have the expected expansion');
                    if (preferences.open) {
                        require(rect($('preferencesSummary')).bottom < rect(form).top && rect(form).top <= rect(mode).top,
                            'semester controls below the title');
                        same(rect(save).right, rect(form).right, 'semester group right edge');
                        paired(fixed ? term : mode, save, fixed ? save.parentElement : form, 'semester picker');
                        if (wide) {
                            same(rect(locale).width, rect(mode).width, 'semester picker width');
                            if (fixed) {
                                same(rect(mode).bottom, rect(term).bottom, 'fixed semester is on the same row');
                                require(rect(mode).right < rect(term).left, 'specified semester follows mode');
                            }
                        }
                        disjoint([mode, fixed ? term : null, save], 'semester controls overlap');
                    } else {
                        require(!mode.checkVisibility() && !save.checkVisibility(), 'closed semester controls are not painted');
                    }
                    if (openers.open) {
                        require(rect($('previewSettingsSummary')).bottom < rect(list).top && fits(list), 'file controls below the title, without overflow');
                        for (const app of apps) {
                            const label = q('label', app), select = q('select', app), action = q('button', app);
                            same(rect(label).left, x, 'file type title');
                            same(rect(action).right, rect(list).right, 'file type group right edge');
                            require(select.labels[0] === label, 'file type is still the accessible label');
                            if (wide) same(rect(select).width, rect(locale).width, 'file type picker width');
                            paired(select, action, action.parentElement, select.id);
                            disjoint([label, select, action], 'file type controls overlap');
                        }
                    } else {
                        require(apps.every(app => !q('select', app).checkVisibility() && !q('button', app).checkVisibility()),
                            'closed opener controls are not painted');
                    }
                }
                return { width: innerWidth, scale: devicePixelRatio, issues };
            })()
            """);
        var issues = metrics.GetProperty("issues");
        string label = $"{size}/{language}/{sample} ({metrics.GetProperty("width")} CSS px)";
        if (issues.GetArrayLength() == 0) Console.WriteLine($"PASS layout {label}");
        else
        {
            string detail = $"{label}: {string.Join(", ", issues.EnumerateArray().Select(issue => issue.GetString()).Distinct())}";
            Console.WriteLine("FAIL layout " + detail);
            failures.Add(detail);
        }
    }

    private async Task CheckAllPageMotionAsync()
    {
        foreach (bool reduced in new[] { false, true })
        {
            await CdpAsync("Emulation.setEmulatedMedia", new { features = new[] { new { name = "prefers-reduced-motion", value = reduced ? "reduce" : "no-preference" } } });
            foreach (string view in new[] { "courses", "review", "deep", "downloads", "settings" })
            {
                Check(await Eval<bool>($$"""
                    (() => {
                        const [panel, nav, heading] = views.get({{Js(view)}});
                        $(nav).click();
                        const target = $(panel === 'reviewView' ? 'reviewScroll' : panel);
                        if ($(panel).hidden || $(nav).getAttribute('aria-current') !== 'page' || document.activeElement !== $(heading) ||
                            [...views.values()].some(([other]) => other !== panel && !$(other).hidden)) return false;
                        const enter = n => n.getAnimations().find(a => a.animationName === 'workspace-enter');
                        if (enter(document.querySelector('.sidebar')) || enter($('reviewFooter')) ||
                            getComputedStyle($('reviewFooter')).transform !== 'none') return false;
                        const animation = enter(target);
                        if ({{(reduced ? "true" : "false")}}) return !animation && getComputedStyle(target).transform === 'none';
                        if (!animation || animation.effect.getTiming().duration !== 280) return false;
                        animation.pause();
                        animation.currentTime = 110;
                        const style = getComputedStyle(target);
                        const opacity = Number(style.opacity), offset = new DOMMatrix(style.transform).f;
                        animation.finish();
                        $(nav).click();
                        return opacity > .5 && opacity < 1 && offset > 0 && offset < 6 &&
                            !target.getAnimations().some(a => a.animationName === 'workspace-enter' && a.playState === 'running');
                    })()
                    """), $"Correct view/focus and {(reduced ? "no" : "280 ms")} entry motion for {view}; sidebar and dock are stable.");
            }
            Console.WriteLine(reduced ? "PASS all five pages switch immediately with reduced motion" :
                "PASS all five pages show an intermediate 280 ms entry frame with no same-page replay or sidebar/dock motion");
        }
    }

    private async Task CapturePolishAsync(string name, string? heading = null)
    {
        if (Environment.GetEnvironmentVariable("MOODLE_WORKSPACE_POLISH_CAPTURE") is not { Length: > 0 } folder) return;
        await WaitJs("$('toast').hidden && !$('mainContent').getAnimations({subtree:true}).some(a => a.animationName === 'workspace-enter' && a.playState === 'running')", "page settles before screenshot");
        await Eval<bool>(heading is null ? "$('mainContent').scrollTop = 0; true;" :
            $"$({Js(heading)}).scrollIntoView({{block: 'start'}}); $('mainContent').scrollTop -= 12; true;");
        await CdpAsync("Runtime.evaluate", new { expression = "new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))", awaitPromise = true });
        await using var image = new FileStream(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write);
        await _browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, image);
    }
}

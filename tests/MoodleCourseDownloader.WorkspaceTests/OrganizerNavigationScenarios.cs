using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    internal async Task RunOrganizerNavigationScenariosAsync(string? legacyCorePath = null)
    {
        string root = AccountPath("organizer-navigation");
        Directory.CreateDirectory(root);
        var fixture = new MoodleFixture();
        var store = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        store.Add("fixture-first", "fixture-first-pass");
        var timing = WorkspaceCatalogTiming.Default with { Background = false };
        await RunCatalogWindowAsync(root, fixture, store, "course-switching", timing,
            test => test.SwitchOrganizerCoursesAsync());
        await RunCatalogWindowAsync(root, fixture, store, "disclosure-and-motion", timing,
            test => test.CheckOrganizerMotionAsync());
        string motionRoot = AccountPath("workspace-micro-motion");
        var motionStore = new AccountStore(Path.Combine(motionRoot, "accounts.dpapi"));
        motionStore.Add("fixture-first", "fixture-first-pass");
        await RunCatalogWindowAsync(motionRoot, new MoodleFixture(), motionStore, "motion", timing,
            test => test.CheckWorkspaceMicroMotionAsync());
        await VerifyOrganizerDefaultFoldersAsync(AccountPath("organizer-default-folders"), timing, legacyCorePath);
        // Give the cold/partial cache scenarios an account catalog not warmed by the earlier tests.
        string cacheRoot = AccountPath("deep-course-cache");
        var cacheFixture = new MoodleFixture();
        var cacheStore = new AccountStore(Path.Combine(cacheRoot, "accounts.dpapi"));
        cacheStore.Add("fixture-first", "fixture-first-pass");
        await RunCatalogWindowAsync(cacheRoot, cacheFixture, cacheStore, "workspace-polish", timing, test => test.CheckWorkspacePolishAsync());
        await VerifyDeepCourseCacheAsync(cacheRoot, cacheFixture, cacheStore, timing);
        Console.WriteLine("6/6 organizer navigation WebView2 scenarios passed.");
    }

    private async Task SwitchOrganizerCoursesAsync()
    {
        await WaitForCourse101();
        await Click("#navReview");
        Check(await Eval<bool>("!!$('reviewCourseSwitch')"), "The organizer offers a course selector without returning home.");
        await WaitForReview(4);
        Check(await Eval<bool>("""
            $('reviewCourseSwitch').value === '101' &&
            [...$('reviewCourseSwitch').querySelectorAll('optgroup')].some(g => g.label === '未归入学期' && !!g.querySelector('[value="104"]')) &&
            $('reviewCourseSwitch').querySelector('[value="101"]').parentNode === $('reviewCourseSwitch').querySelector('[value="102"]').parentNode &&
            $('reviewCourseSwitch').querySelector('[value="103"]').parentNode !== $('reviewCourseSwitch').querySelector('[value="101"]').parentNode
            """), "The selector identifies the reviewed course and includes courses outside the home filter, grouped by semester.");

        string term = await Eval<string>("$('termFilter').value");
        await Eval<bool>("""
            bridge.addEventListener('message', event => {
                const { type, data } = event.data;
                if (type === 'review' && data.open && data.courses[0]?.id === 102) window.oldOrganizerReply = data;
            });
            true;
            """);
        var second = _fixture.HoldNextDirectory(102);
        try
        {
            await Change("#reviewCourseSwitch", "102");
            await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitJs("state.review?.courses[0]?.id === 102 && state.review.scanning && !$('reviewCourseSwitch').disabled",
                "the initial response releases the selector during an ordinary scan");
            await Change("#reviewCourseSwitch", "103");
            await WaitForReview(1);
            Check(await Eval<bool>("state.review.courses[0].id === 103 && $('reviewCourseSwitch').value === '103' && " +
                "[...state.review.files.values()].every(file => file.courseId === 103) && state.courseId === 101"),
                "Switching while B is scanning shows only C and doesn't change the home selection.");
        }
        finally { second.Release.TrySetResult(); }

        Check(await Eval<bool>("""
            (() => {
                handlers.review(window.oldOrganizerReply);
                handlers.review({ ...window.oldOrganizerReply, open: false, organizerRequestId: 0 });
                return $('reviewCourseSwitch').value === '103' && state.review.courses[0].id === 103;
            })()
            """), "Late open replies and old scan snapshots cannot replace the new course.");
        await Click("#backToCourses");
        Check(await Eval<bool>($"$('termFilter').value === {Js(term)} && state.courseId === 101"),
            "Returning home preserves the semester filter.");
        await Click("#archiveSemester");
        await WaitJs("state.view === 'review' && !!state.review?.semester && !state.review.scanning", "semester archive review");
        Check(await Eval<bool>("$('reviewCourseSwitch').value === '' && $('libraryPanel').hidden && state.review.courses.length === 2"),
            "The selector leaves a semester archive intact rather than auto-selecting a single course.");
        await Change("#reviewCourseSwitch", "101");
        await WaitForReview(4);
        Check(await Eval<bool>("!state.review.semester && $('reviewCourseSwitch').value === '101'"),
            "A deliberate selection converts the archive view into a single-course review.");

        // Hold the first native response and any following scan responses for the same review, to test a slow bridge deterministically.
        await Eval<bool>("""
            window.heldOrganizerReplies = [];
            window.originalReviewHandler = handlers.review;
            handlers.review = data => {
                const first = window.heldOrganizerReplies[0];
                if (first ? data.id === first.id : data.open && data.organizerRequestId === state.organizerRequest?.id)
                    window.heldOrganizerReplies.push(data);
                else window.originalReviewHandler(data);
            };
            true;
            """);
        await Change("#reviewCourseSwitch", "102");
        await WaitJs("window.heldOrganizerReplies.length > 0 && $('reviewCourseSwitch').disabled && $('reviewWorkspace').inert",
            "new course waits for the matching reply and the old menu is inert");
        await Change("#reviewCourseSwitch", "103");
        Check(await Eval<bool>("state.organizerRequest.course === 102 && $('reviewCourseSwitch').value === '102'"),
            "A duplicate change before acknowledgement cannot switch another course or replace the pending selection.");
        await Click("#backToCourses");
        Check(await Eval<bool>("""
            (() => {
                handlers.review = window.originalReviewHandler;
                for (const reply of window.heldOrganizerReplies) handlers.review(reply);
                return state.view === 'courses' && state.review.courses[0].id === 102 && !state.organizerRequest;
            })()
            """), "A reply received after leaving the organizer is retained without navigating or moving focus.");
        await Click("#navReview");
        await WaitJs("state.view === 'review' && !state.review.scanning && $('reviewCourseSwitch').value === '102'", "reopened second course");
        await Eval<bool>("openReview({ scope: 'course', course: 999 }); true;");
        await WaitJs("!state.organizerRequest && !$('reviewCourseSwitch').disabled && $('toast').textContent.includes('重新选择课程')",
            "native rejection releases the selector");
        Check(await Eval<bool>("state.review.courses[0].id === 102 && $('reviewCourseSwitch').value === '102' && !$('reviewWorkspace').inert"),
            "The last valid course remains visible after a rejected selection.");

        Check(await Eval<bool>("""
            (() => {
                const select = $('reviewCourseSwitch');
                const lock = (object, key, value) => {
                    const previous = object[key];
                    object[key] = value;
                    renderOrganizerCourseSwitch();
                    const disabled = select.disabled;
                    object[key] = previous;
                    return disabled;
                };
                const blocked = lock(state, 'picking', true) && lock(state, 'weekRequest', state.review.id) &&
                    lock(state.review, 'zipBusy', true) && lock(state, 'download', {status: 'running'});
                renderOrganizerCourseSwitch();
                return blocked && !select.disabled;
            })()
            """), "A picker, week save, ZIP expansion, and transfer each block switching, but don't permanently lock it.");
        Check(_fixture.Transfers.IsEmpty && _picks == 0, "Course switching never opens a destination picker or transfers a file.");
        Console.WriteLine("PASS organizer course switch across semesters, old scan and held reply isolation, native rejection, and busy-state guards");
    }

    private async Task CheckOrganizerMotionAsync()
    {
        await WaitForCourse101();
        // A restored catalog can render before sign-in settles; sign-in rebuilds the course detail DOM.
        await WaitJs("state.session.status === 'ready' && !!document.querySelector('.course-section > summary')",
            "live course directory before testing native disclosure focus");
        // The preceding test window can return native focus to the runner's main window.
        Form.Activate();
        _browser.Focus();
        await CdpAsync("Emulation.setFocusEmulationEnabled", new { enabled = true });
        await CdpAsync("Emulation.setEmulatedMedia", new { features = new[] { new { name = "prefers-reduced-motion", value = "no-preference" } } });
        await CdpAsync("Runtime.evaluate", new
        {
            expression = "new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true))))",
            awaitPromise = true
        });
        await CheckDisclosureAsync(".course-section > summary");
        Check(await Eval<bool>("""
            window.checkPageEnter = (trigger, page) => {
                $(trigger).click();
                const node = $(page);
                const animation = node.getAnimations().find(a => a.animationName === 'workspace-enter');
                if (!animation || animation.effect.getTiming().duration !== 280) return false;
                animation.pause();
                animation.currentTime = 110;
                const { opacity, transform } = getComputedStyle(node);
                const y = new DOMMatrix(transform).f;
                animation.finish();
                return Number(opacity) > .5 && Number(opacity) < 1 && y > 0 && y < 6;
            };
            window.checkPageEnter('navReview', 'reviewScroll')
            """), "Entering the organizer uses a 280 ms fade and short move, with a visible middle frame.");
        await WaitForReview(4);
        Check(await Eval<bool>("""
            renderReview();
            $('navReview').click();
            !$('reviewScroll').getAnimations().some(a => a.playState === 'running') &&
            getComputedStyle($('reviewFooter')).transform === 'none'
            """), "Data repaint and same-page navigation do not replay entry; the fixed footer never moves.");

        await CheckDisclosureAsync("#libraryPanel > summary");
        await Eval<bool>("state.review.failures = [{item: 'fixture', reason: 'test'}]; renderReview(); true;");
        await CheckDisclosureAsync("#scanFailures > summary");

        await Eval<bool>("$('reviewList').querySelector('.file-button').focus(); true;");
        await KeyAsync("F10", 121, modifiers: 8);
        await WaitJs("!$('reviewChangeCategoryAction').hidden && !$('reviewContextMenu').hidden", "right-click disclosure control");
        string menuArrow = await Eval<string>("getComputedStyle($('reviewChangeCategoryAction'), '::before').transform");
        await KeyAsync("Enter", 13);
        Check(await Eval<bool>($"$('reviewChangeCategoryAction').getAttribute('aria-expanded') === 'true' && " +
            $"!$('reviewCategorySubmenu').hidden && getComputedStyle($('reviewChangeCategoryAction'), '::before').transform !== {Js(menuArrow)}"),
            "The keyboard opens the right-click category list and flips its arrow.");
        await KeyAsync("Escape", 27);
        Check(await Eval<bool>("$('reviewContextMenu').hidden && $('reviewChangeCategoryAction').getAttribute('aria-expanded') === 'false'"),
            "Closing the menu resets its disclosure state.");

        Check(await Eval<bool>("""
            (() => {
                const toggle = $('categoryDrawerToggle'), panel = $('categoryDrawerPanel');
                const target = panel.querySelector('button');
                const backing = document.querySelector('.category-drawer-backing');
                const hit = () => {
                    const r = target.getBoundingClientRect();
                    return target.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2));
                };
                const opacityTransition = () => panel.getAnimations().find(a => a.transitionProperty === 'opacity');
                getComputedStyle(panel).opacity;
                toggle.click();
                const enter = opacityTransition();
                if (!enter || enter.effect.getTiming().duration !== 320) return false;
                enter.pause(); enter.currentTime = 130;
                const entryAlpha = Number(getComputedStyle(panel).opacity);
                if (!(entryAlpha > 0 && entryAlpha < 1 && hit() && getComputedStyle(panel).transform === 'none' &&
                    backing.getAnimations().some(a => a.transitionProperty === 'transform'))) return false;
                panel.getAnimations().forEach(a => a.finish());
                backing.getAnimations().forEach(a => a.finish());
                target.focus();
                toggle.click();
                const exit = opacityTransition();
                if (!exit || exit.effect.getTiming().duration !== 320) return false;
                exit.pause(); exit.currentTime = 130;
                const closing = getComputedStyle(panel);
                const safe = panel.inert && !hit() && closing.visibility === 'visible' && closing.pointerEvents === 'none' &&
                    Number(closing.opacity) > 0 && Number(closing.opacity) < 1 && document.activeElement === toggle;
                panel.getAnimations().forEach(a => a.finish());
                return safe && getComputedStyle(panel).visibility === 'hidden';
            })()
            """), "Drawer animates both ways for 320 ms, has stable targets on open, and immediately returns focus and stops accepting input on close.");
        Check(await Eval<bool>("window.checkPageEnter('backToCourses', 'coursesView')"), "Returning home animates in the other direction.");

        await Click("#navSettings");
        Check(await Eval<bool>("!$('settingsView').querySelector('.diagnostics, #diagnostics, #compare, #comparison')"),
            "Settings no longer exposes connection diagnostics.");
        await CheckDisclosureAsync("#preferencesDisclosure > summary", "#preferenceMode");
        await CheckClosingDisclosureTabAsync();
        await CheckDisclosureAsync("#previewSettingsDisclosure > summary");
        await Eval<bool>("handlers.download({status: 'complete', open: true, title: 'fixture', libraryDirectories: ['fixture']}); true;");
        await CheckDisclosureAsync(".result-details > summary");
        await CheckCompactDisclosureMotionAsync();

        await CdpAsync("Emulation.setEmulatedMedia", new { features = new[] { new { name = "prefers-reduced-motion", value = "reduce" } } });
        await Click("#navSettings");
        Check(await Eval<bool>("""
            (() => {
                const details = $('preferencesDisclosure'), summary = $('preferencesSummary');
                const size = () => details.getBoundingClientRect().height;
                const closed = size();
                summary.click();
                const immediate = details.open && size() > closed + 1 && !details.getAnimations({ subtree: true }).length;
                summary.click();
                return immediate && !details.open && size() === closed && !details.getAnimations({ subtree: true }).length;
            })()
            """), "Reduced motion opens and closes a native disclosure in the same frame.");
        await Click("#navCourses");
        Check(await Eval<bool>("""
            $('navReview').click();
            $('categoryDrawerToggle').click();
            const panel = $('categoryDrawerPanel');
            const openedImmediately = !$('reviewScroll').getAnimations().length && !panel.getAnimations().length &&
                !panel.inert && getComputedStyle(panel).opacity === '1';
            $('categoryDrawerToggle').click();
            openedImmediately && panel.inert && getComputedStyle(panel).visibility === 'hidden' && !panel.getAnimations().length
            """), "Reduced motion makes page entry and both drawer directions immediate.");
        Console.WriteLine("PASS native disclosures (190 ms open / 150 ms close, keyboard, rapid reversal, 350 CSS px zh/en, reduced motion), 280 ms navigation, and 320 ms category drawer with stable targets");
    }

    private async Task CheckWorkspaceMicroMotionAsync()
    {
        Task<string> SetMotion(string value) => CdpAsync("Emulation.setEmulatedMedia",
            new { features = new[] { new { name = "prefers-reduced-motion", value } } });
        await SetMotion("no-preference");
        await WaitForCourse101();
        await WaitJs("state.session.status === 'ready'", "live directory motion fixture");
        await Change("#yearFilter", "");
        await Change("#termFilter", "");
        Check(await Eval<bool>("""
            (() => {
                const target = $('courseDetail');
                const body = () => target.querySelector('.course-detail-body');
                const probe = window.testDirectoryMotion = { courses: [], animation: null, valid: true };
                new MutationObserver(() => {
                    const node = body();
                    const animation = node?.getAnimations()[0];
                    if (!animation || probe.animation === animation) return;
                    probe.animation = animation;
                    probe.courses.push(state.courseId);
                    const duration = animation.effect.getTiming().duration;
                    animation.pause();
                    animation.currentTime = duration / 2;
                    const style = getComputedStyle(node);
                    probe.valid &&= duration === 160 && Number(style.opacity) > .85 && Number(style.opacity) < 1 &&
                        style.transform === 'none' && !node.inert;
                }).observe(target, { childList: true });
                return !body().getAnimations().length;
            })()
            """), "Automatic course selection and filters do not animate the initial directory.");

        var cold = _fixture.HoldNextDirectory(102);
        try
        {
            await Click(".course-entry[data-course='102']");
            await cold.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(await Eval<bool>("state.directory.loading && testDirectoryMotion.courses.length === 0"),
                "A loading directory does not fade.");
        }
        finally { cold.Release.TrySetResult(); }
        await WaitJs("state.courseId === 102 && !!state.directory?.sections", "cold course 102 ready");
        Check(await Eval<bool>("testDirectoryMotion.courses.join() === '102' && testDirectoryMotion.valid"),
            "The first ready directory fades once for 160 ms, with a visible middle frame and no movement.");
        await Click(".course-entry[data-course='102']");
        await Eval<bool>("handlers.directory({ ...state.directory, catalogUpdate: true }); true");
        Check(await Eval<bool>("testDirectoryMotion.courses.join() === '102' && testDirectoryMotion.animation.playState === 'idle'"),
            "Reselecting or repainting the same course does not replay; replacing its body cancels the old fade.");

        var late = _fixture.HoldNextDirectory(103);
        try
        {
            await Click(".course-entry[data-course='103']");
            await late.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Click(".course-entry[data-course='101']");
        }
        finally { late.Release.TrySetResult(); }
        await WaitJs("state.directories.has(103)", "late directory cached after switching away");
        Check(await Eval<bool>("state.courseId === 101 && !!document.querySelector('[data-activity=\"13\"]') && " +
            "testDirectoryMotion.courses.join() === '102,101' && testDirectoryMotion.valid"),
            "A warm selection animates immediately; a late reply cannot replace or animate it.");

        await SetMotion("reduce");
        await WaitJs("testDirectoryMotion.animation.playState === 'idle'", "reduced-motion preference stops an active directory fade");
        await Click(".course-entry[data-course='102']");
        await Click(".course-entry[data-course='101']");
        Check(await Eval<bool>("testDirectoryMotion.courses.join() === '102,101' && " +
            "getComputedStyle(document.querySelector('.course-detail-body')).opacity === '1'"),
            "Switching courses with reduced motion is immediate.");
        await CheckArrowMotionAsync(".course-section > summary", 0);
        await Click("#organizeCourse");
        await WaitForReview(4);
        await Click("#toggleDownloadChecks");
        await CheckDownloadButtonMotionAsync(0);
        await SetMotion("no-preference");
        await CheckDownloadButtonMotionAsync(120);
        Check(_fixture.Transfers.IsEmpty, "Motion and checkboxes alone do not transfer files.");
        await Click("#navCourses");
        _fixture.FailDirectoryFor = 104;
        try
        {
            await Click(".course-entry[data-course='104']");
            await WaitJs("state.courseId === 104 && !!$('retryDirectory')", "directory failure for a new selection");
        }
        finally { _fixture.FailDirectoryFor = 0; }
        await Click("#retryDirectory");
        await WaitJs("state.courseId === 104 && !!state.directory?.sections", "successful same-course retry");
        Check(await Eval<bool>("testDirectoryMotion.courses.join() === '102,101'"),
            "Neither an error nor a successful same-course retry replays the course-switch reveal.");
        await Click(".course-entry[data-course='101']");
        await CheckArrowMotionAsync(".course-section > summary", 140);
        await Click("#navSettings");
        Check(await Eval<bool>("testDirectoryMotion.courses.join() === '102,101,101' && " +
            "testDirectoryMotion.animation.playState === 'idle' && testDirectoryMotion.valid"),
            "Leaving the courses view stops its active reveal.");
        await CheckArrowMotionAsync("#preferencesDisclosure > summary", 140);
        await CheckArrowMotionAsync("#previewSettingsDisclosure > summary", 140);
        await SetMotion("reduce");
        await CheckArrowMotionAsync("#preferencesDisclosure > summary", 0);
        await CheckArrowMotionAsync("#previewSettingsDisclosure > summary", 0);
        Console.WriteLine("PASS workspace micro-motion: directory 160 ms, download enable 120 ms, disclosures 140 ms, and reduced motion");
    }

    private async Task CheckDownloadButtonMotionAsync(int duration)
    {
        Check(await Eval<bool>($$"""
            (() => {
                const button = $('chooseLocation');
                const opacity = () => Number(getComputedStyle(button).opacity);
                const motion = () => button.getAnimations().find(a => a.transitionProperty === 'opacity');
                const [first, second] = $('reviewList').querySelectorAll('input[id^="check-"]:not(:disabled)');
                const disabledOpacity = opacity();
                const disabledText = button.textContent;
                if (!first || !second || first.checked || second.checked || !button.disabled || disabledOpacity >= 1) return false;
                first.click();
                const animation = motion();
                if (button.disabled || !button.textContent.includes('1')) return false;
                if ({{duration}}) {
                    if (animation?.effect.getTiming().duration !== {{duration}}) return false;
                    animation.pause();
                    animation.currentTime = {{duration}} / 2;
                    if (!(opacity() > disabledOpacity && opacity() < 1)) return false;
                } else if (animation || opacity() !== 1) return false;
                second.click();
                if (button.disabled || !button.textContent.includes('2') || motion() !== animation) return false;
                first.click(); second.click();
                return button.disabled && button.textContent === disabledText && opacity() === disabledOpacity &&
                    !motion() && getComputedStyle($('reviewFooter')).transform === 'none';
            })()
            """), $"Only enabling the download action transitions opacity ({duration} ms); gate, count and disabling are immediate.");
    }

    private async Task CheckArrowMotionAsync(string selector, int duration)
    {
        Check(await Eval<bool>($$"""
            (() => {
                const summary = document.querySelector({{Js(selector)}});
                const details = summary.parentElement;
                const arrow = () => getComputedStyle(summary, '::before').transform;
                for (let i = 0; i < 2; i++) {
                    const wasOpen = details.open, before = arrow();
                    summary.click();
                    arrow();
                    const animation = summary.getAnimations({ subtree: true }).find(a => a.transitionProperty === 'transform');
                    if (details.open === wasOpen) return false;
                    if ({{duration}}) {
                        if (animation?.effect.getTiming().duration !== {{duration}}) return false;
                        animation.pause(); animation.currentTime = {{duration}} / 2;
                        const middle = arrow();
                        animation.finish();
                        if (middle === before || middle === arrow()) return false;
                    } else if (animation) return false;
                    if (Math.sign(new DOMMatrix(arrow()).a) !== (wasOpen ? 1 : -1)) return false;
                }
                return true;
            })()
            """), $"Native disclosure changes state immediately and its arrow rotates ({duration} ms): {selector}");
    }

    private async Task CheckDisclosureAsync(string selector, string? controlSelector = null)
    {
        string summary = $"document.querySelector({Js(selector)})";
        bool? initiallyOpen = await Eval<bool?>($"{summary}.focus(); document.hasFocus() && document.activeElement === {summary} ? {summary}.parentElement.open : null");
        Check(initiallyOpen.HasValue, "Disclosure can receive keyboard focus: " + selector);
        string initial = initiallyOpen == true ? "true" : "false";
        string changed = initiallyOpen == true ? "false" : "true";
        await KeyAsync("Enter", 13);
        await WaitJs($"{summary}.parentElement.open === {changed}", "Enter toggles " + selector);
        await WaitJs($"!{summary}.getAnimations({{ subtree: true }}).some(a => a.transitionProperty === 'transform')",
            "the disclosure arrow reaches its resting position");
        Check(await Eval<bool>($$"""
            (() => {
                const node = {{summary}};
                const arrow = getComputedStyle(node, '::before');
                return arrow.content !== 'none' && Math.sign(new DOMMatrix(arrow.transform).a) === ({{changed}} ? -1 : 1) &&
                    document.activeElement === node;
            })()
            """), "Disclosure has a state-specific arrow and keeps keyboard focus: " + selector);
        await KeyAsync(" ", 32);
        await WaitJs($"{summary}.parentElement.open === {initial}", "Space restores " + selector);
        await CheckDisclosureContentMotionAsync(selector, controlSelector);
    }

    private async Task CheckDisclosureContentMotionAsync(string selector, string? controlSelector = null)
    {
        // The native details content lives in the UA shadow tree, not in details.getAnimations().
        // Sample its painted frames instead of trying to pause a synthetic transition.
        string expression = $$"""
            (async () => {
                const summary = document.querySelector({{Js(selector)}}), details = summary?.parentElement;
                const controlSelector = {{Js(controlSelector ?? "")}};
                const control = controlSelector ? details?.querySelector(controlSelector) : null;
                if (!summary?.getClientRects().length) return 'panel is not visible';
                const nextFrame = () => new Promise(requestAnimationFrame);
                const style = () => getComputedStyle(details, '::details-content');
                const frame = () => {
                    const css = style();
                    return { size: parseFloat(css.blockSize), alpha: Number(css.opacity), visibility: css.contentVisibility };
                };
                const openFrame = f => f.size > 1 && f.alpha === 1 && f.visibility === 'visible';
                const closedFrame = f => f.size === 0 && f.alpha === 0 && f.visibility === 'hidden';
                const framesUntil = async stop => {
                    const start = performance.now(), frames = [frame()];
                    while (!stop(frames.at(-1)) && performance.now() - start < 850) {
                        await nextFrame();
                        frames.push(frame());
                    }
                    return frames;
                };
                const middle = (f, size) => f.size > .5 && f.size < size - .5 && f.alpha > 0 && f.alpha < 1 && f.visibility === 'visible';
                const relativeTitle = () => summary.getBoundingClientRect().top - details.getBoundingClientRect().top;
                const duration = () => Math.round(parseFloat(style().transitionDuration) * 1000);
                const wasOpen = details.open;
                details.open = false;
                const initial = await framesUntil(closedFrame);
                if (!closedFrame(initial.at(-1))) return `no closed state for the content: ${JSON.stringify(initial.at(-1))}`;
                const title = relativeTitle();
                summary.click();
                if (!details.open || duration() !== 190) return `opening does not take 190 ms: ${style().transition}`;
                const entering = await framesUntil(openFrame), open = entering.at(-1);
                if (!openFrame(open) || !entering.some(f => middle(f, open.size)) || Math.abs(relativeTitle() - title) >= .5)
                    return `invalid opening frames: ${JSON.stringify(entering)}`;

                if (control) {
                    control.focus({ preventScroll: true });
                    if (document.activeElement !== control) return 'open content control cannot be focused';
                    summary.focus({ preventScroll: true });
                }
                summary.click();
                if (details.open || duration() !== 150) return `closing does not take 150 ms: ${style().transition}`;
                if (control) {
                    control.focus({ preventScroll: true });
                    if (getComputedStyle(control).interactivity !== 'inert' || document.activeElement !== summary)
                        return 'closing content remains interactive';
                }
                const exiting = await framesUntil(closedFrame);
                if (!closedFrame(exiting.at(-1)) || !exiting.some(f => middle(f, open.size)))
                    return `invalid closing frames: ${JSON.stringify(exiting)}`;

                summary.click();
                const interrupt = await framesUntil(f => f.alpha > .12);
                if (!interrupt.some(f => middle(f, open.size))) return 'could not sample the opening before reversal';
                summary.click();
                frame();
                await nextFrame();
                summary.click();
                const reopened = (await framesUntil(openFrame)).at(-1);
                if (!details.open || !openFrame(reopened) || Math.abs(reopened.size - open.size) > 1)
                    return 'rapid close/reopen does not settle at the natural height';
                details.open = wasOpen;
                await framesUntil(wasOpen ? openFrame : closedFrame);
                return '';
            })()
            """;
        using var result = JsonDocument.Parse(await CdpAsync("Runtime.evaluate", new { expression, awaitPromise = true, returnByValue = true }));
        Check(!result.RootElement.TryGetProperty("exceptionDetails", out _), result.RootElement.GetRawText());
        string issue = result.RootElement.GetProperty("result").GetProperty("value").GetString()!;
        Check(issue.Length == 0, $"Disclosure content motion for {selector}: {issue}");
    }

    private async Task CheckClosingDisclosureTabAsync()
    {
        await Eval<bool>("$('preferencesDisclosure').open = true; true;");
        await WaitJs("getComputedStyle($('preferencesDisclosure'), '::details-content').opacity === '1'", "settings disclosure fully open");
        await Eval<bool>("""
            (() => {
                const details = $('preferencesDisclosure'), summary = $('preferencesSummary');
                summary.focus({ preventScroll: true });
                // Close just before the browser runs the trusted Tab's default focus action.
                document.addEventListener('keydown', e => {
                    if (e.key !== 'Tab') return;
                    summary.click();
                    const css = getComputedStyle(details, '::details-content');
                    window.testClosingTab = !details.open && parseFloat(css.blockSize) > 0 && document.activeElement === summary;
                }, { capture: true, once: true });
                return true;
            })()
            """);
        await KeyAsync("Tab", 9);
        Check(await Eval<bool>("window.testClosingTab === true && document.activeElement === $('libraryContentPreference')"),
            "A real Tab during the closing transition skips the outgoing controls to the next setting.");
    }

    private async Task CheckCompactDisclosureMotionAsync()
    {
        await CdpAsync("Emulation.setDeviceMetricsOverride", new { width = 350, height = 530, deviceScaleFactor = 1, mobile = false });
        try
        {
            await WaitJs("innerWidth === 350", "350 CSS px disclosure viewport");
            foreach (string language in new[] { UiStrings.English, UiStrings.Chinese })
            {
                await Click("#navSettings");
                await SetInterfaceLanguageAsync(language);
                await CheckDisclosureContentMotionAsync("#previewSettingsDisclosure > summary");
                await Eval<bool>("""
                    handlers.download({ status: 'complete', open: true, title: 'fixture',
                        libraryDirectories: Array.from({ length: 12 }, (_, i) => `${i} ${'long-directory-'.repeat(17)}`) });
                    true;
                    """);
                await CheckDisclosureContentMotionAsync(".result-details > summary");
                await Eval<bool>("document.querySelector('.result-details').open = true; true;");
                await WaitJs("getComputedStyle(document.querySelector('.result-details'), '::details-content').opacity === '1'", "long result list fully open");
                Check(await Eval<bool>("""
                    (() => {
                        const details = document.querySelector('.result-details'), main = $('mainContent');
                        const list = details.querySelector('ul'), last = list.lastElementChild;
                        last.scrollIntoView({ block: 'end' });
                        return list.scrollWidth <= list.clientWidth + 1 && main.scrollWidth <= main.clientWidth + 1 &&
                            main.scrollTop > 0 && last.getBoundingClientRect().bottom <= main.getBoundingClientRect().bottom + 1;
                    })()
                    """), $"Long result paths wrap and the last row can be scrolled into view at 350 CSS px ({language}).");
            }
        }
        finally { await CdpAsync("Emulation.clearDeviceMetricsOverride", new { }); }
    }

    private async Task VerifyOrganizerDefaultFoldersAsync(string root, WorkspaceCatalogTiming timing, string? legacyCorePath)
    {
        string vault = Path.Combine(root, "accounts.dpapi");
        string directory = Path.Combine(root, "library");
        string firstRoot = Directory.CreateDirectory(Path.Combine(root, "课程 A")).FullName;
        string secondRoot = Directory.CreateDirectory(Path.Combine(root, "课程 B")).FullName;
        var store = new AccountStore(vault);
        var library = new CourseLibraryStore(directory);
        if (legacyCorePath is null)
        {
            var first = store.Add("fixture-first", "fixture-first-pass");
            var writer = new CourseLibraryState(persist: snapshot => library.Save(first, snapshot));
            Check(writer.SetRoot(101, firstRoot) && writer.SetRoot(102, secondRoot), "Seed two distinct saved course folders.");
        }
        else
        {
            SeedLegacyOrganizerRoots(legacyCorePath, vault, directory, firstRoot, secondRoot);
            Console.WriteLine($"PASS seeded distinct 101/102 defaults through the old core: {Path.GetFullPath(legacyCorePath)}");
        }

        var account = store.Load().DefaultAccount ?? throw new InvalidOperationException("The new core cannot read the seeded default account.");
        string libraryFile = Directory.GetFiles(directory, "*.dpapi").Single();
        string LibraryHash() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(libraryFile)));
        string initialHash = LibraryHash();
        var fixture = new MoodleFixture();
        string temporary = Directory.CreateDirectory(Path.Combine(root, "temporary-download")).FullName;
        await RunCatalogWindowAsync(root, fixture, store, "saved-folders-online", timing, async ui =>
        {
            await ui.WaitForCourse101();
            await ui.Click("#navReview");
            await ui.WaitOrganizerRootAsync(101, firstRoot);
            await ui.WaitLibraryInspectionAsync();
            await ui.Change("#reviewCourseSwitch", "102");
            await ui.WaitOrganizerRootAsync(102, secondRoot);
            await ui.WaitLibraryInspectionAsync();
            await ui.Change("#reviewCourseSwitch", "101");
            await ui.WaitOrganizerRootAsync(101, firstRoot);
            await ui.WaitLibraryInspectionAsync();
            Check(LibraryHash() == initialHash && fixture.Transfers.IsEmpty, "Online switching alone does not rewrite the library or transfer files.");

            await ui.Change("#reviewCourseSwitch", "103");
            await ui.WaitOrganizerRootAsync(103, null);
            await ui.WaitForReview(1);
            int picks = 0;
            ui._testCatalogPicker = () => { ++picks; return temporary; };
            Check(fixture.Transfers.IsEmpty && await ui.Eval<bool>("!$('saveHint') && $('chooseLocation').textContent === '临时选址并下载 1 份'"),
                "An unconfigured course offers only a temporary destination and waits for confirmation.");
            await ui.Click("#chooseLocation");
            await ui.WaitNewLibraryDownloadAsync();
            Check(picks == 1 && fixture.Transfers.SequenceEqual([31]), "Confirmation downloads only the selected fixture file.");
            CheckDisk(temporary, 31);
        });
        var restored = library.Load(account);
        Check(restored is not null && restored.GetCourse(101).RootDirectory == firstRoot && restored.GetCourse(102).RootDirectory == secondRoot &&
            restored.GetCourse(103).RootDirectory is null && restored.TemporaryDownloads.Any(entry => entry.Key == "103:31" &&
                Path.GetFullPath(entry.Path).StartsWith(temporary + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)),
            "A temporary download records its output separately and neither replaces nor creates a course default.");
        string postTransferHash = LibraryHash();

        fixture.Offline = true;
        fixture.Directories.Clear();
        fixture.Metadata.Clear();
        fixture.Transfers.Clear();
        await RunCatalogWindowAsync(root, fixture, store, "saved-folders-offline", timing, async ui =>
        {
            await ui.WaitForCourse101();
            await ui.WaitJs("state.session.status === 'unavailable' && $('sessionNotice').textContent.includes('当前为缓存清单。')",
                "offline session with a cached directory");
            await ui.Click("#navReview");
            await ui.WaitOrganizerRootAsync(101, firstRoot);
            Check(await ui.Eval<bool>("!$('reviewCourseSwitch').querySelector('[value=\"102\"]').disabled && $('reviewCourseSwitch').querySelector('[value=\"104\"]').disabled"),
                "Offline switching allows a cached course and disables a known course without a cached directory.");
            await ui.Change("#reviewCourseSwitch", "102");
            await ui.WaitOrganizerRootAsync(102, secondRoot);
            await ui.Change("#reviewCourseSwitch", "103");
            await ui.WaitOrganizerRootAsync(103, null);
            Check(await ui.Eval<bool>("$('chooseLocation').disabled"), "Offline review cannot start a transfer.");
        });
        Check(LibraryHash() == postTransferHash && fixture.Directories.IsEmpty && fixture.Metadata.IsEmpty && fixture.Transfers.IsEmpty,
            "Offline reopening and switching preserve the library bytes and perform no directory, metadata or transfer reads.");

        var firstCookies = store.ReadDefaultSession(account);
        fixture.Offline = false;
        var second = store.Add("fixture-second", "fixture-second-pass");
        store.SetDefault(second);
        await RunCatalogWindowAsync(root, fixture, store, "saved-folders-other-account", timing, async ui =>
        {
            await ui.WaitForCourse101();
            await ui.Click("#navReview");
            await ui.WaitOrganizerRootAsync(101, null);
        });

        var unbound = new AccountStore(Path.Combine(root, "unbound-accounts.dpapi"));
        new SessionStore(Path.Combine(root, "legacy.dpapi")).Save(firstCookies);
        await RunCatalogWindowAsync(root, fixture, unbound, "saved-folders-unbound", timing, async ui =>
        {
            await ui.WaitForCourse101();
            await ui.Click("#navReview");
            await ui.WaitOrganizerRootAsync(101, null, persistent: false);
            ui._testCatalogPicker = () => temporary;
            await ui.Click("#libraryPanel summary");
            await ui.Click("#libraryLocations .library-location-row:first-child button");
            await ui.WaitOrganizerRootAsync(101, temporary, persistent: false);
        });
        await RunCatalogWindowAsync(root, fixture, unbound, "saved-folders-unbound-reopen", timing, async ui =>
        {
            await ui.WaitForCourse101();
            await ui.Click("#navReview");
            await ui.WaitOrganizerRootAsync(101, null, persistent: false);
        });
        Check(LibraryHash() == postTransferHash && Directory.GetFiles(directory, "*.dpapi").Length == 1 && fixture.Transfers.IsEmpty,
            "The other account and unbound session never inherit or rewrite the original saved folders.");
        Console.WriteLine("PASS separate defaults through online/offline switching, unchanged read-only library hash, temporary destination, and account/session isolation");
    }

    private Task WaitOrganizerRootAsync(long course, string? path, bool persistent = true)
    {
        string summary = path is null ? "未设置默认文件夹" : $"{(persistent ? "已保存" : "仅本次会话")} · 默认：{path}";
        return WaitJs($$"""
            state.view === 'review' && !state.organizerRequest && state.review && !state.review.scanning &&
            state.review.libraryPersistent === {{(persistent ? "true" : "false")}} && $('reviewCourseSwitch').value === '{{course}}' &&
            $('libraryPanelSummary').textContent === {{Js(summary)}} &&
            $('librarySessionScope').hidden === {{(persistent || path is not null ? "true" : "false")}} &&
            $('libraryLocations').querySelector('.library-location-path')?.textContent === {{Js(path ?? "未设置默认文件夹")}}
            """, $"course {course} displays the expected {(persistent ? "saved" : "session-only")} default folder");
    }

    private static void SeedLegacyOrganizerRoots(string corePath, string vault, string directory, string firstRoot, string secondRoot)
    {
        // Load the previous binary in isolation so the test cannot accidentally seed with the current serializer.
        var context = new AssemblyLoadContext("organizer-legacy-core", isCollectible: true);
        try
        {
            var assembly = context.LoadFromAssemblyPath(Path.GetFullPath(corePath));
            Type LegacyType(Type current) => assembly.GetType(current.FullName!, throwOnError: true)!;
            Type accountType = LegacyType(typeof(AccountStore));
            object accountStore = Activator.CreateInstance(accountType, vault)!;
            object account = accountType.GetMethod(nameof(AccountStore.Add))!.Invoke(accountStore, ["fixture-first", "fixture-first-pass"])!;
            Type stateType = LegacyType(typeof(CourseLibraryState));
            object writer = Activator.CreateInstance(stateType, [null, null])!;
            var setRoot = stateType.GetMethod(nameof(CourseLibraryState.SetRoot))!;
            Check(setRoot.Invoke(writer, [101L, firstRoot]) is true && setRoot.Invoke(writer, [102L, secondRoot]) is true,
                "The old core accepts both course folders.");
            object snapshot = stateType.GetMethod(nameof(CourseLibraryState.Capture))!.Invoke(writer, null)!;
            Type libraryType = LegacyType(typeof(CourseLibraryStore));
            object library = Activator.CreateInstance(libraryType, directory)!;
            Check(libraryType.GetMethod(nameof(CourseLibraryStore.Save))!.Invoke(library, [account, snapshot, CancellationToken.None]) is true,
                "The old core persistently saves the fixture course defaults.");
        }
        finally { context.Unload(); }
    }
}

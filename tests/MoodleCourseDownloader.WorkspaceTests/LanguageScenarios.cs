using System.Globalization;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    internal async Task RunLanguageScenariosAsync()
    {
        string root = AccountPath("interface-language");
        Directory.CreateDirectory(root);
        string file = Path.Combine(root, "preferences.json");
        File.WriteAllText(file, """{"Mode":2,"Semester":"2026/09","CheckLikelyExistingFiles":false,"PreviewApplications":{"Pdf":{"Mode":1}}}""");
        string zip = Path.Combine(root, "chosen.zip");
        File.WriteAllBytes(zip, TestCourseZip("original tutorial"));
        var fixture = new MoodleFixture();
        var store = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        store.Add("fixture-first", "fixture-first-pass");
        var timing = WorkspaceCatalogTiming.Default with { Background = false };
        string destination = Path.Combine(root, "downloads");
        var titles = new List<string>();
        var first = new WorkspaceScenarios(root, null, fixture, store, "language-first", timing,
            (title, _) => { titles.Add(title); return destination; },
            confirmZipRead: _ => throw new InvalidOperationException("Local ZIP test must not request a remote read."),
            pickZipArchive: _ => zip);
        await RunZipWindowAsync(first, async ui =>
        {
            await ui.SwitchLanguageAndKeepStateAsync();
            await ui.CheckEnglishNativePreviewAsync();
            await ui.SwitchLanguageDuringDownloadAsync(destination, titles);
        });
        var reopened = new WorkspaceScenarios(root, null, fixture, store, "language-restart", timing);
        await RunZipWindowAsync(reopened, async ui =>
        {
            await ui.WaitForCourse101();
            Check(ui.Form.Text == "Moodly" &&
                await ui.Eval<bool>("document.documentElement.lang === 'en' && document.title === 'Moodly' && $('termFilter').value === '2026/09'"),
                "A fresh process-equivalent window uses the saved English choice and the original semester preference.");
            await ui.Click("#navSettings");
            await ui.WaitJs("$('interfaceLanguage').value === 'en' && !($('settingsView').hidden)", "English settings after restart");
            byte[] before = File.ReadAllBytes(file);
            using (var handle = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await ui.Change("#interfaceLanguage", UiStrings.Chinese);
                await ui.WaitJs("!$('interfaceLanguage').hasAttribute('aria-busy') && $('languageNotice').textContent.includes('Could not save')", "language save failure in the original language");
                Check(before.SequenceEqual(File.ReadAllBytes(file)) && ui.Form.Text == "Moodly" &&
                    await ui.Eval<bool>("document.documentElement.lang === 'en' && $('interfaceLanguage').value === 'en'"),
                    "An atomic save failure preserves the old selection, disk file, and window title.");
            }
            await ui.Eval<bool>("send('saveLanguage', { requestId: ++languageRequest, language: 'xx' }); true;");
            await ui.WaitJs("$('languageNotice').textContent === 'Choose a supported interface language.'", "invalid-language guard");
            Check(before.SequenceEqual(File.ReadAllBytes(file)), "An invalid request did not touch the preferences.");
            await ui.SetInterfaceLanguageAsync(UiStrings.Chinese);
            var saved = new CoursePreferencesStore(file).Load();
            Check(saved.Language == UiStrings.Chinese && saved.Mode == StartupCourseFilterMode.FixedSemester && saved.Semester == "2026/09" &&
                saved.PreviewApplications!.ContainsKey(CoursePreviewKind.Pdf), "Retry succeeds without replacing other settings.");
            await ui.Eval<bool>("send('libraryContentPreference',{enabled:true}); send('savePreferences',{mode:'All'}); send('saveLanguage',{requestId:++languageRequest,language:'en'}); true;");
            await ui.WaitJs("document.documentElement.lang === 'en'", "last queued preference receipt");
            saved = new CoursePreferencesStore(file).Load();
            Check(saved.CheckLikelyExistingFiles && saved.Language == "en" && saved.Mode == StartupCourseFilterMode.All &&
                saved.PreviewApplications!.ContainsKey(CoursePreviewKind.Pdf), "Queued settings should not overwrite one another.");
            Console.WriteLine("PASS consecutive preference writes retain language, content check, filter and preview application");
        });
        string newProfile = Path.Combine(root, "no-preferences");
        Directory.CreateDirectory(newProfile);
        CultureInfo previousUi = CultureInfo.CurrentUICulture;
        WorkspaceScenarios fresh;
        try
        {
            // Simulate a different Windows display language without changing this computer's settings.
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            fresh = new(newProfile, null, new(), new(Path.Combine(newProfile, "accounts.dpapi")), "profile", timing);
        }
        finally { CultureInfo.CurrentUICulture = previousUi; }
        await RunZipWindowAsync(fresh, async ui =>
        {
            await ui.WaitJs("document.documentElement.hasAttribute('data-language-ready')", "first-launch UI language");
            Check(await ui.Eval<bool>("document.documentElement.lang === 'en' && document.title === 'Moodly' && $('interfaceLanguage').value === 'en'") &&
                ui.Form.Text == "Moodly" && !File.Exists(Path.Combine(newProfile, "preferences.json")),
                "Without a language preference a non-Chinese Windows display locale opens both surfaces in English.");
            await ui.WaitJs("state.session.status === 'signin' && !state.courses.length", "empty account sign-in state");
            Check(await ui.Eval<bool>("""
                (() => {
                    const session = state.session;
                    try {
                        state.session = { ...session, status: 'loading' };
                        updateCoursesSurface();
                        return !document.querySelector('#courseCount, #courseEmptyMessage') &&
                            $('courseEmptyTitle').textContent === 'Loading courses';
                    } finally { state.session = session; updateCoursesSurface(); }
                })() && !$('login').disabled && $('login').textContent === 'Sign in to Moodle'
                """), "The empty/loading surface omits filler but retains the sign-in action.");
        });
        Console.WriteLine("5/5 language WebView2 scenarios passed (live state and ZIP, native preview, active transfer, restart and save failure, and Windows display language).");
    }

    private async Task SwitchLanguageAndKeepStateAsync()
    {
        await WaitForCourse101();
        Check(Form.Text == "Moodly" && await Eval<bool>("document.documentElement.lang === 'zh-Hans' && document.title === 'Moodly' && $('interfaceLanguage').value === 'zh-Hans'"),
            "A legacy preferences file opens in Chinese.");
        Check(await Eval<bool>("""
            (() => {
                const shown = $('courseList').querySelectorAll('.course-entry').length;
                return document.querySelector('[data-i18n="app.brand"]').textContent === 'Moodly' &&
                    document.querySelector('[data-i18n="app.subtitle"]').textContent === '课件下载与整理' &&
                    document.querySelector('img.brand-icon[src="Moodly.svg"]')?.naturalWidth === 1024 && !$('courseCount') &&
                    $('filterCount').textContent === (shown === state.courses.length ? `${shown} 门` : `${shown}/${state.courses.length} 门`);
            })()
            """), "The brand and one live course count are visible in Chinese.");
        await SetActivity(11, true);
        await Click("#organizeCourse");
        await WaitForReview(4);
        Check(await Eval<bool>("""
            !$('organizeHint') && !$('moveCount').textContent &&
            !document.querySelector('.review-preview-hint') && !document.querySelector('.category-drawer-heading small') &&
            document.querySelector('#libraryPanel > summary span').textContent === '下载位置与分类' &&
            !$('libraryPanelSummary').hidden && $('libraryPanelSummary').textContent === '未设置默认文件夹' &&
            !document.querySelector('#deepOrganizeView header p, #weekHelp, #reviewList .evidence') &&
            $('downloadWeekPrefix').labels[0].textContent.trim() === '文件名加周次（如 Week3-）' &&
            !$('downloadWeekPrefix').hasAttribute('aria-describedby') &&
            $('deepCandidatesHeading').textContent === '待整理课件' && $('deepCreate').textContent === '创建归类任务' &&
            $('deepApply').textContent === '应用所选分类' && $('downloadCard').textContent === '暂无下载任务'
            """), "The Chinese organizer, week option, download empty state and Deep Organize show only the approved copy.");
        await Click(RowSelector(2, ".check-target input"));
        await ClickZipActionAsync("指定本地 ZIP");
        await WaitForReview(6);
        await WaitJs("$('zipNotice').textContent.includes('展开 2 份，原 ZIP 单独保留。')", "Chinese ZIP message before switching");
        Check(_fixture.Transfers.IsEmpty, "Review and local ZIP expansion did not request download bodies.");
        var loginCount = _fixture.Logins.Count;
        var directoryCount = _fixture.Directories.Count;
        var metadataCount = _fixture.Metadata.Count;
        await Click("#navSettings");
        Form.Size = Form.MinimumSize;
        await WaitJs("window.innerWidth <= 760", "minimum application window");
        await WaitJs("$('accountsList').textContent.includes('fixture-first')", "fixture settings published");
        await CheckCompactSettingsAsync(english: false);
        await Eval<bool>("""
            window.beforeLanguage = {
                document, review: state.review, rows: [...document.querySelectorAll('.review-row')],
                checked: [...document.querySelectorAll('.review-row input:checked')].map(input => input.id).join(','),
                account: $('accountsList').firstElementChild
            };
            $('interfaceLanguage').focus(); true;
            """);
        await SetInterfaceLanguageAsync(UiStrings.English);
        Check(Form.Text == "Moodly", "The native main window title retains the brand after a language change.");
        Console.WriteLine("English copy and layout: " + await Eval<string>("""
            JSON.stringify({ organizer: $('moveCount').textContent,
                activity: document.querySelector('.activity-view-link')?.textContent,
                library: document.querySelector('#libraryPanel > summary span').textContent,
                deep: $('deepCandidatesHeading').textContent,
                count: $('filterCount').textContent, courses: state.courses.length,
                zip: $('zipNotice').textContent,
                focus: document.activeElement?.id, screen: [innerWidth, innerHeight],
                scroll: [document.body.scrollWidth, $('mainContent').scrollWidth, $('mainContent').clientWidth] })
            """));
        Check(await Eval<bool>($$"""
            (() => {
                const lang = $('interfaceLanguage'), r = lang.getBoundingClientRect();
                const original = [...document.querySelectorAll('.file-name')].find(n => n.textContent === {{Js(MoodleFixture.LongFileName)}});
                const shown = $('courseList').querySelectorAll('.course-entry').length;
                return document === beforeLanguage.document && state.review === beforeLanguage.review &&
                    beforeLanguage.rows.every((row, i) => row === document.querySelectorAll('.review-row')[i]) &&
                    beforeLanguage.checked === [...document.querySelectorAll('.review-row input:checked')].map(input => input.id).join(',') &&
                    beforeLanguage.account === $('accountsList').firstElementChild && document.activeElement === lang &&
                    $('settingsHeading').textContent === 'Settings' && $('languageHeading').textContent === 'Interface language' &&
                    $('languageNotice').textContent === 'Interface language changed.' && $('connectionStatus').textContent === 'Connected' &&
                    document.title === 'Moodly' && document.querySelector('[data-i18n="app.brand"]').textContent === 'Moodly' &&
                    document.querySelector('[data-i18n="app.subtitle"]').textContent === 'Course Downloads & Organization' &&
                    document.querySelector('img.brand-icon[src="Moodly.svg"]')?.naturalWidth === 1024 && $('termFilter').value === '2026/09' && state.courseId === 101 &&
                    document.querySelectorAll('[data-activity="11"]')[0].checked &&
                    $('zipNotice').textContent.includes('Expanded 2 files; original ZIP kept separately.') && $('zipNotice').textContent.includes('Manually selected local ZIP snapshot') &&
                    !$('organizeHint') && !$('moveCount').textContent &&
                    document.querySelector('.activity-view-link')?.textContent === 'View Moodle activities (1)' &&
                    document.querySelector('#libraryPanel > summary span').textContent === 'Download locations and categories' &&
                    $('deepCandidatesHeading').textContent === 'Materials to organize' &&
                    $('deepCreate').textContent === 'Create classification task' && $('deepApply').textContent === 'Apply selected categories' &&
                    $('downloadWeekPrefix').labels[0].textContent.trim() === 'Add week to filename (e.g. Week3-)' &&
                    $('downloadCard').textContent === 'No downloads yet' &&
                    !$('courseCount') && $('filterCount').textContent === (shown === state.courses.length ? `${shown} shown` : `${shown}/${state.courses.length} courses`) &&
                    original?.closest('.review-row').querySelector('.check-target input').getAttribute('aria-label') === 'Download ' + {{Js(MoodleFixture.LongFileName)}} &&
                    document.body.scrollWidth <= innerWidth && $('mainContent').scrollWidth <= $('mainContent').clientWidth &&
                    r.left >= 0 && r.right <= innerWidth && r.top >= 0 && r.bottom <= innerHeight && !lang.disabled;
            })()
            """), "English redraws static, dynamic, and accessible copy at minimum size without replacing controls, losing focus, or modifying data.");
        await CdpAsync("Emulation.setDeviceMetricsOverride", new { width = 400, height = 650, deviceScaleFactor = 1, mobile = false });
        try
        {
            await WaitJs("innerWidth === 400", "400 px settings viewport");
            await CheckCompactSettingsAsync(english: true);
        }
        finally { await CdpAsync("Emulation.clearDeviceMetricsOverride", new { }); }
        Check(_fixture.Logins.Count == loginCount && _fixture.Directories.Count == directoryCount &&
            _fixture.Metadata.Count == metadataCount && _fixture.Transfers.IsEmpty, "The live switch makes no Moodle request or download.");
        await Click("#accountAdd");
        Check(await Eval<bool>("$('accountDialog').open && $('accountDialogTitle').textContent === 'Add account'"),
            "The shorter Add button still opens the clearly titled Add account dialog.");
        await SubmitAccount("fixture-first", "fixture-test-duplicate");
        await WaitJs("$('accountNotice').textContent === 'This Moodle username is already saved.'", "localized account validation from the host");
        Check(_accountStore.Load().Accounts.Count == 1, "Duplicate account validation made no change.");
        Form.ClientSize = new Size((int)Math.Ceiling(1240 * Form.DeviceDpi / 96.0),
            (int)Math.Ceiling(800 * Form.DeviceDpi / 96.0));
        Console.WriteLine("PASS Chinese default, live English WebView2 text, native title, accessible names, ZIP status, minimum-size layout, preserved controls and account validation; no extra Moodle requests");
    }

    private async Task CheckCompactSettingsAsync(bool english)
    {
        Check(await Eval<bool>($$"""
            (() => {
                const settings = $('settingsView'), pause = $('accountPause'), prefs = $('preferenceMode');
                const row = $('accountsList').querySelector('.account-entry');
                const controls = row?.querySelector('.actions'), rect = pause?.getBoundingClientRect();
                return !settings.hidden &&
                    !settings.querySelector('.diagnostics, #diagnostics, #comparison, #compare, #languageHelp, #libraryCheckHelp, [data-i18n="account.help"], [data-i18n="settings.previewHelp"]') &&
                    !$('interfaceLanguage').hasAttribute('aria-describedby') && !$('libraryContentPreference').hasAttribute('aria-describedby') &&
                    !$('libraryContentPreference').checked &&
                    $('accountAdd').textContent === {{Js(english ? "Add account" : "添加账户")}} &&
                    row?.querySelector('.pill')?.textContent === {{Js(english ? "Automatic sign-in" : "自动登录")}} &&
                    controls?.lastElementChild === pause && pause.textContent === {{Js(english ? "Turn off automatic sign-in" : "关闭自动登录")}} &&
                    getComputedStyle(pause).borderTopStyle === 'solid' && getComputedStyle(pause).borderTopColor !== 'rgba(0, 0, 0, 0)' &&
                    rect.width > 0 && Math.abs(rect.right - row.getBoundingClientRect().right) <= 1 &&
                    $('preferencesHeading').textContent === {{Js(english ? "Default semester" : "默认学期")}} &&
                    prefs.getAttribute('aria-labelledby') === 'preferencesHeading' && prefs.value === 'FixedSemester' &&
                    prefs.options[1].value === 'All' && prefs.options[1].textContent === {{Js(english ? "All courses" : "全部课程")}} &&
                    $('preferenceTerm').value === '2026/09' && $('savePreferences').textContent === {{Js(english ? "Save" : "保存")}} &&
                    $('previewSettingsHeading').textContent === {{Js(english ? "Default opening method" : "默认打开方式")}} &&
                    $('preview-mode-Image')?.labels[0]?.firstChild?.textContent === {{Js(english ? "Images" : "图片")}} &&
                    $('mainContent').scrollWidth <= $('mainContent').clientWidth;
            })()
            """), $"{(english ? "English" : "Chinese")} settings omit explanations and diagnostics, keep the controls, and align the outlined sign-in button to the right.");
    }

    private async Task CheckEnglishNativePreviewAsync()
    {
        // Do not show the school login browser, even in tests.
        using (var login = new LoginForm(UiStrings.English))
        {
            Check(login.Icon == Branding.WindowIcon && Form.Icon == Branding.WindowIcon, "Main and login windows use the embedded Moodly icon.");
            Check(login.Text == "School account sign-in" && Descendants(login).OfType<Label>().Any(label => label.Text == "Check the origin and sign in on the school's page."),
                "App-owned login chrome is English before loading the external page.");
        }
        await Click("#navCourses");
        await Click(".course-entry[data-course='102']");
        await WaitJs("!!document.querySelector('[data-activity=\"21\"]')", "second course with fixture image");
        await Click(".activity-row .item-link");
        WorkspacePreviewDialog? dialog = null;
        try
        {
            await WaitUntil(() => (dialog = Application.OpenForms.OfType<WorkspacePreviewDialog>().SingleOrDefault()) is not null,
                "English native preview");
            var buttons = Descendants(dialog!).OfType<Button>().ToArray();
            Check(dialog!.Icon == Branding.WindowIcon, "The native preview shares the Moodly icon.");
            Check(dialog!.Text == "Lab 2.png" && buttons.Any(button => button.Text == "Back to course materials") &&
                buttons.Any(button => button.Text == "Organize and download"), "Native preview buttons are localized but its raw filename is unchanged.");
        }
        finally { if (dialog is { IsDisposed: false }) dialog.Close(); }
        await WaitJs("!$('coursesView').hidden && !!document.querySelector('[data-activity=\"21\"]')", "return from English preview");
        await Click(".course-entry[data-course='101']");
        await WaitForCourse101();
        Console.WriteLine("PASS English native preview and app-owned login text; no school login page opened");
    }

    private async Task SwitchLanguageDuringDownloadAsync(string destination, List<string> titles)
    {
        _fixture.Transfers.Clear();
        await OpenTwoFileSelectionAsync();
        var body = _fixture.HoldNextBody(12);
        try
        {
            await Click("#chooseLocation");
            await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(12));
            await WaitStatus("Downloading");
            Check(titles.SequenceEqual(["Choose materials location"]), "The native folder prompt received the English title.");
            await Click("#navSettings");
            await Eval<bool>("window.liveDownload = state.download; window.liveProgress = $('transferProgress'); true;");
            int loginCount = _fixture.Logins.Count;
            await SetInterfaceLanguageAsync(UiStrings.Chinese);
            Check(await Eval<bool>("state.download === liveDownload && $('transferProgress') === liveProgress && $('downloadStatus').textContent === '正在下载'"),
                "The Chinese switch refreshes the active, hidden download without replacing its progress bar.");
            await SetInterfaceLanguageAsync(UiStrings.English);
            Check(await Eval<bool>("state.download === liveDownload && $('transferProgress') === liveProgress && $('downloadStatus').textContent === 'Downloading' && $('cancelDownload').textContent === 'Cancel download'") &&
                _fixture.Logins.Count == loginCount && !body.Cancelled.Task.IsCompleted,
                "Switching back keeps the same job and active transfer.");
            await Click("#navDownloads");
        }
        finally { body.Release.TrySetResult(); }
        await WaitStatus("Download complete");
        Check(_fixture.Transfers.Order().SequenceEqual([11, 12]), "Each confirmed body was fetched exactly once.");
        CheckDisk(destination, 11);
        CheckDisk(destination, 12);
        Console.WriteLine("PASS bidirectional change during a held body transfer; one fetch per file and original saved bytes");
    }

    private async Task SetInterfaceLanguageAsync(string language)
    {
        await Change("#interfaceLanguage", language);
        await WaitJs($"document.documentElement.lang === {Js(language)} && $('interfaceLanguage').value === {Js(language)} && !$('interfaceLanguage').hasAttribute('aria-busy')",
            "language acknowledgment for " + language);
    }
}

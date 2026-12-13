using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    private const string NoRedundantReviewText = "!document.querySelector('#checkedCount, #saveHint, #libraryNotice, #organizeHint, .review-download-summary') && " +
        "![...document.querySelectorAll('.library-status-detail')].some(node => /保留勾选|Selection kept/i.test(node.textContent))";

    internal async Task RunUiCopyScenariosAsync(string? captureDirectory)
    {
        if (captureDirectory is not null) Directory.CreateDirectory(captureDirectory);
        var timing = CatalogTestTiming with { Background = false };
        await CheckRetainedDownloadCopyAsync(captureDirectory, timing);
        await CheckTemporaryDownloadCopyAsync(captureDirectory, timing);
        Console.WriteLine("2/2 UI copy WebView2 scenarios passed.");
    }

    private async Task CheckRetainedDownloadCopyAsync(string? captureDirectory, WorkspaceCatalogTiming timing)
    {
        string root = AccountPath("ui-copy-retained");
        string destination = Directory.CreateDirectory(Path.Combine(root, "existing-course")).FullName;
        var fixture = new MoodleFixture { AdditionalPrimaryFiles = 33 };
        var store = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        store.Add("fixture-first", "fixture-first-pass");
        var account = store.Load().DefaultAccount!;
        var libraries = new CourseLibraryStore(Path.Combine(root, "library"));
        var library = new CourseLibraryState(persist: snapshot => libraries.Save(account, snapshot));
        Check(library.SetRoot(101, destination), "Seed the course default without changing the application profile.");
        int[] remaining = [41, 42, 43];
        foreach (int id in new[] { 11, 12, 131, 132 }.Concat(Enumerable.Range(44, 30)))
            await File.WriteAllBytesAsync(Path.Combine(destination, MoodleFixture.Name(id)), MoodleFixture.Bytes(id));

        await RunCatalogWindowAsync(root, fixture, store, "profile", timing, async ui =>
        {
            await ui.OpenCourseLibraryReviewAsync(37);
            const string eligible = "reviewDownloadSelection(state.review).selected.length";
            const string retained = "reviewDownloadSelection(state.review).retainedIntent";
            await ui.WaitJs($"{eligible} === 3 && {retained} === 34 && !$('chooseLocation').disabled", "three eligible files, 34 retained checks");
            string threeLabel = await ui.Eval<string>("$('chooseLocation').textContent");
            await ui.CaptureFirstRunAsync(captureDirectory, "review-three-zh.png");
            await ui.Click(".library-status-cell .file-disclosure > summary");
            Check(await ui.Eval<bool>("!state.review.picked.size && document.querySelector('.library-status-cell .file-disclosure[open] span').textContent.includes('existing-course')"),
                "Expanded local path is complete and independent of classification picks.");

            foreach (int id in remaining)
                await File.WriteAllBytesAsync(Path.Combine(destination, MoodleFixture.Name(id)), MoodleFixture.Bytes(id));
            await ui.Click("#libraryPanel > summary");
            await ui.Click("#libraryRefresh");
            await ui.WaitJs($"!state.review.libraryStatus.checking && {eligible} === 0 && {retained} === 37 && $('chooseLocation').disabled", "all 37 checks retained but no eligible download");
            await ui.Click("#libraryPanel > summary");
            await ui.CaptureFirstRunAsync(captureDirectory, "review-retained-zh.png");
            Console.WriteLine("37 retained, 0 eligible; footer: " + (await ui.Eval<string>("$('reviewFooter').innerText")).ReplaceLineEndings(" / "));
            Check(await ui.Eval<bool>(NoRedundantReviewText) && threeLabel == "下载 3 份" &&
                await ui.Eval<bool>("$('chooseLocation').textContent === '下载' && $('reviewViewCount').textContent === '37 份' && $('reviewSubtitle').hidden"),
                "Footer and rows must omit redundant copy while the CTA shows only a nonzero eligible count.");

            int pickCalls = 0;
            ui._testCatalogPicker = () => { ++pickCalls; return destination; };
            await ui.Eval<bool>("$('chooseLocation').click(); true;");
            Check(pickCalls == 0 && fixture.Transfers.IsEmpty, "No picker or transfer when every checked file already exists.");

            await ui.SetReviewLanguageAsync("en");
            Check(await ui.Eval<bool>($"{NoRedundantReviewText} && {retained} === 37 && $('chooseLocation').disabled && $('chooseLocation').textContent === 'Download'"),
                "Changing language never resurrects the redundant copy or discards the 37 retained checks.");
            Console.WriteLine("PASS 37/37 retained in Chinese and English; CTA Download 3 -> disabled Download; no picker or transfer");
        });
    }

    private async Task CheckTemporaryDownloadCopyAsync(string? captureDirectory, WorkspaceCatalogTiming timing)
    {
        string root = AccountPath("ui-copy-temporary");
        var fixture = new MoodleFixture();
        var store = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        store.Add("fixture-first", "fixture-first-pass");
        var account = store.Load().DefaultAccount!;
        string libraryPath = Path.Combine(root, "library");
        var libraries = new CourseLibraryStore(libraryPath);
        var library = new CourseLibraryState(persist: snapshot => libraries.Save(account, snapshot));
        string direct = Directory.CreateDirectory(Path.Combine(root, "lecture")).FullName;
        string temporary = Path.Combine(root, "one-download");
        Check(library.SetOverrides(new Dictionary<string, string?> { ["101:11"] = "Assignment", ["101:12"] = "Lecture" }) &&
            library.SetCategoryDirectory(101, "Lecture", direct), "Seed a course with just one configured category.");

        await RunCatalogWindowAsync(root, fixture, store, "profile", timing, async ui =>
        {
            await ui.OpenCourseLibraryReviewAsync(4);
            await ui.WaitLibraryStateAsync("101:11", "Unconfigured");
            await ui.WaitLibraryStateAsync("101:12", "Missing");
            await ui.Click("#toggleDownloadChecks");
            await ui.Click($"#check-{await ui.ReviewRowIdAsync("101:11")}");
            await ui.Click($"#check-{await ui.ReviewRowIdAsync("101:12")}");
            string vaultFile = Directory.GetFiles(libraryPath, "*.dpapi").Single();
            byte[] originalVault = await File.ReadAllBytesAsync(vaultFile);
            Check(await ui.Eval<bool>(NoRedundantReviewText + " && !$('chooseLocation').disabled && $('chooseLocation').textContent === '临时选址并下载 2 份'"),
                "A configured file plus an unconfigured file advertise the temporary picker on the CTA, not in helper text.");
            await ui.SetReviewLanguageAsync("en");
            await ui.CdpAsync("Emulation.setDeviceMetricsOverride", new { width = 420, height = 390, deviceScaleFactor = 1, mobile = false });
            try
            {
                await ui.WaitJs("innerWidth <= 420 && innerHeight <= 390", "narrow/short English review viewport");
                Check(await ui.Eval<bool>("""
                    (() => {
                        const button = $('chooseLocation'), bounds = button.getBoundingClientRect();
                        return button.textContent === 'Choose temporary folder and download 2 files' && !button.disabled &&
                            bounds.left >= 0 && bounds.top >= 0 && bounds.right <= innerWidth + 1 && bounds.bottom <= innerHeight + 1 &&
                            button.scrollWidth <= button.clientWidth + 1 && document.body.scrollWidth <= innerWidth + 1;
                    })()
                    """), "The English CTA fits and stays visible in a narrow and short WebView2 window.");
                await ui.CaptureFirstRunAsync(captureDirectory, "review-temporary-en-narrow.png");
            }
            finally { await ui.CdpAsync("Emulation.clearDeviceMetricsOverride", new { }); }

            await ui.SetReviewLanguageAsync("zh-Hans");
            int picks = 0;
            ui._testCatalogPicker = () => ++picks == 1 ? null : temporary;
            await ui.Click("#chooseLocation");
            await ui.WaitJs("!state.picking && !$('chooseLocation').disabled", "picker cancellation restores the CTA");
            Check(picks == 1 && fixture.Transfers.IsEmpty && !Directory.Exists(temporary) &&
                (await File.ReadAllBytesAsync(vaultFile)).SequenceEqual(originalVault),
                "Cancel creates no directory, sends no transfer and leaves the location store byte-for-byte unchanged.");

            await ui.Click("#chooseLocation");
            await ui.WaitNewLibraryDownloadAsync();
            Check(picks == 2 && fixture.Transfers.Order().SequenceEqual([11, 12]), "Only the two named selections transfer after confirming once.");
            CheckDisk(temporary, 11);
            CheckDisk(direct, 12);
        });
        var saved = libraries.Load(account)!;
        Check(saved.GetCourse(101).RootDirectory is null && saved.ResolveDirectory(101, "Lecture") == direct &&
            saved.ResolveDirectory(101, "Assignment") is null, "The temporary destination never becomes a default or category folder.");
        Console.WriteLine("PASS mixed destinations in Chinese and narrow English; cancel sent 0 transfers; confirm sent 2 to separate destinations with default unchanged");
    }

    private async Task SetReviewLanguageAsync(string language)
    {
        await Click("#navSettings");
        await SetInterfaceLanguageAsync(language);
        await Click("#navReview");
    }
}

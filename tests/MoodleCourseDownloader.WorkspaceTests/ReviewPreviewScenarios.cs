using System.Security.Cryptography;
using Microsoft.Web.WebView2.WinForms;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    private static readonly byte[] EditedPreview = [.. MoodleFixture.Bytes(21), .. "notes added locally"u8];

    internal async Task RunReviewPreviewScenariosAsync()
    {
        string root = AccountPath("review-preview-scenarios");
        var timing = CatalogTestTiming with { Background = false };
        var store = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        store.Add("fixture-first", "fixture-first-pass");
        var first = store.Load().DefaultAccount!;
        var library = new CourseLibraryStore(Path.Combine(root, "library"));

        string local = Path.Combine(root, "custom-lecture");
        Directory.CreateDirectory(local);
        string original = Path.Combine(local, MoodleFixture.Name(11));
        await File.WriteAllBytesAsync(original, EditedPreview);
        var snapshot = new CourseLibraryState(persist: value => library.Save(first, value));
        Check(snapshot.AddCategory(101, "Preview Fixture", out var custom) && snapshot.SetCategoryDirectory(101, custom.Id, local) &&
            snapshot.SetOverrides(new Dictionary<string, string?> { ["101:11"] = custom.Id }), "Prepare a custom-category fixture.");
        Check(snapshot.RecordFile(new("101:11", local, original, new(StrongETag: "\"baseline\""),
            Convert.ToHexString(SHA256.HashData(MoodleFixture.Bytes(21))))), "Create a known baseline different from the current local bytes.");

        var fixture = new MoodleFixture { AdditionalPrimaryFiles = 6, HoldMetadata = 46 };
        fixture.SetRemoteVersion(131, "\"folder\"", MoodleFixture.Bytes(21));
        fixture.SetRemoteVersion(12, "\"lecture\"", MoodleFixture.Bytes(21));
        await RunCatalogWindowAsync(root, fixture, store, "preview-in-scan", timing,
            test => test.PreviewWhileScanningAsync(original, custom.Id, library, first));

        string destination = Path.Combine(root, "temporary-destination");
        await RunCatalogWindowAsync(root, fixture, store, "preview-download", timing,
            test => test.SaveFormalPreviewSourceAsync(destination));
        var indexed = library.Load(first)!.TemporaryDownloads.Single(file => file.Key == "101:12");
        Check(File.Exists(indexed.Path) && Path.GetRelativePath(destination, indexed.Path).StartsWith("2026", StringComparison.Ordinal) &&
            Path.GetFileName(indexed.Path) == "Lecture 2 (2).pdf",
            "Index actual formal output, not a preview or a placeholder.");
        await File.WriteAllBytesAsync(indexed.Path, EditedPreview);
        fixture.Offline = true;
        await RunCatalogWindowAsync(root, fixture, store, "preview-restart-offline", timing,
            test => test.PreviewAfterRestartAsync(true));

        fixture.Offline = false;
        store.Add("fixture-second", "fixture-second-pass");
        store.SetDefault(store.Load().Accounts.Single(account => account.Username == "fixture-second"));
        await RunCatalogWindowAsync(root, fixture, store, "preview-other-account", timing,
            test => test.PreviewAfterRestartAsync(false));
        Console.WriteLine("4/4 organizer preview WebView2 scenarios passed.");
    }

    private async Task PreviewWhileScanningAsync(string original, string customCategory, CourseLibraryStore library,
        SavedMoodleAccount account)
    {
        await WaitForCourse101();
        await Click("#organizeCourse");
        await _fixture.MetadataStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await WaitJs("state.review?.scanning && [...state.review.files.values()].some(file => file.key === '101:11' && !file.pendingMetadata)",
            "first wave of organizer items");
        await WaitLibraryInspectionAsync();
        var before = library.Load(account)!;
        string filter = await Eval<string>($"categoryFilterKey(101, {Js(customCategory)})");
        await Change("#reviewFilter", filter);
        int knownRow = await ReviewRowIdAsync("101:11");
        await Click(RowSelector(knownRow, ".file-button"));
        string checkedExpression = $"document.getElementById('check-{knownRow}').checked";
        bool beforeCheck = await Eval<bool>(checkedExpression);
        await RightClickReviewRowAsync(knownRow);
        bool picked = await Eval<bool>($"state.review.picked.has({knownRow})");
        bool afterCheck = await Eval<bool>(checkedExpression);
        Check(picked && afterCheck == beforeCheck && _fixture.Transfers.IsEmpty,
            $"Menu alone must not change the row or fetch a body: picked={picked}, checked={beforeCheck}->{afterCheck}, transfers={string.Join(',', _fixture.Transfers)}.");

        await ChooseReviewPreviewWithMouseAsync();
        await CheckPreviewDialogAsync("本地课件", EditedPreview);
        Check(_fixture.Transfers.IsEmpty && File.ReadAllBytes(original).SequenceEqual(EditedPreview) &&
            File.ReadAllBytes(original).Length == EditedPreview.Length && library.Load(account)!.Files.SequenceEqual(before.Files),
            "Local preview reads edited bytes with zero body requests, unchanged original and baseline.");
        Check(await Eval<bool>($"state.review.scanning && state.review.picked.has({knownRow}) && document.getElementById('reviewFilter').value === {Js(filter)}"),
            "Returning to the organizer keeps the filter and picked item during a held scan.");

        await Change("#reviewFilter", "all");
        await WaitJs("[...state.review.files.values()].some(file => file.fileName.toLowerCase().endsWith('.zip') && !file.pendingMetadata)",
            "unpreviewable ZIP row is ready for context actions");
        int archive = await Eval<int>("[...state.review.files.values()].find(file => file.fileName.toLowerCase().endsWith('.zip'))?.id || 0");
        string originalCategory = await Eval<string>($"String(state.review.files.get({archive}).category)");
        bool originalCheck = await Eval<bool>($"document.getElementById('check-{archive}').checked");
        await RightClickReviewRowAsync(archive);
        Check(await Eval<bool>("!document.getElementById('reviewChangeCategoryAction').hidden && document.getElementById('reviewPreviewAction').hidden"),
            "An unpreviewable ZIP can be reclassified from its context menu without offering a preview.");
        await Click("#reviewChangeCategoryAction");
        await WaitJs("!document.getElementById('reviewCategorySubmenu').hidden", "ZIP category choices");
        string targetCategory = await Eval<string>($$"""
            (() => {
                const file = state.review.files.get({{archive}});
                return categorySpecs.find(spec => !spec.custom && String(spec.id) !== String(file.category) &&
                    categoryTargetAvailable(file, spec))?.key || '';
            })()
            """);
        Check(!string.IsNullOrEmpty(targetCategory), "At least one category can accept the ZIP row.");
        bool selectedZipCategory = await Eval<bool>($$"""
            (() => {
                const choice = [...document.querySelectorAll('#reviewCategorySubmenu button')].find(button => button.dataset.category === {{Js(targetCategory)}});
                if (!choice) return false;
                choice.click();
                return true;
            })()
            """);
        Check(selectedZipCategory, "The context menu exposes the selected valid category.");
        await WaitJs($"String(state.review.files.get({archive}).category) === {Js(targetCategory)} && !!state.review.undo",
            "ZIP context-menu category change");
        await Click("#undoMove");
        await WaitJs($"String(state.review.files.get({archive}).category) === {Js(originalCategory)} && " +
            $"document.getElementById('check-{archive}').checked === {(originalCheck ? "true" : "false")}",
            "ZIP undo restores classification without changing its download check");

        int member = await Eval<int>("[...state.review.files.values()].find(file => file.fileName === 'Lab 7.pdf')?.id || 0");
        await RightClickReviewRowAsync(member);
        await ChooseReviewPreviewWithMouseAsync();
        await CheckPreviewDialogAsync("Moodle 临时预览", MoodleFixture.Bytes(21));
        Check(_fixture.Transfers.SequenceEqual([131]) && library.Load(account)!.TemporaryDownloads.Count == 0 &&
            await Eval<bool>("state.review.scanning && !state.download"), "Only the selected folder member is fetched; it is not a download.");

        int lecture = await ReviewRowIdAsync("101:12");
        _fixture.FailBodyFor = 12;
        await RightClickReviewRowAsync(lecture);
        await Click("#reviewPreviewAction");
        await WaitJs("document.getElementById('reviewPreviewProgress').hidden && document.getElementById('toast').textContent.includes('无法打开预览')",
            "preview error feedback");
        _fixture.FailBodyFor = 0;
        _fixture.SlowFile = true;
        await RightClickReviewRowAsync(lecture);
        await Click("#reviewPreviewAction");
        await _fixture.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(6));
        await Click("#cancelReviewPreview");
        await _fixture.SlowCancelled.Task.WaitAsync(TimeSpan.FromSeconds(6));
        _fixture.SlowFile = false;
        Check(!Application.OpenForms.OfType<WorkspacePreviewDialog>().Any() && library.Load(account)!.TemporaryDownloads.Count == 0,
            "Failure or cancellation does not open a deferred dialog or record a download.");
        _fixture.ReleaseMetadata.TrySetResult();
        await WaitJs("!state.review.scanning && state.review.files.size === 10", "scan remains usable after preview");
        Console.WriteLine("PASS right-click + held scan, edited local bytes/zero transfers, one folder member/cleaned cache, failure/cancellation");
    }

    private async Task SaveFormalPreviewSourceAsync(string destination)
    {
        await WaitForCourse101();
        await Click("#organizeCourse");
        await WaitJs("state.review && !state.review.scanning && state.review.files.size === 10", "download source list");
        await WaitLibraryInspectionAsync();
        int lecture = await ReviewRowIdAsync("101:12");
        await Click("#toggleDownloadChecks");
        await Click($"#check-{lecture}");
        Check(await Eval<bool>("[...state.review.files.values()].filter(file => file.checked && canCheckFile(file)).length === 1"),
            "Exactly one formal download selected.");
        string folder = Path.Combine(destination, "2026_09 算法与数据结构", "Lecture");
        Directory.CreateDirectory(folder);
        string sentinel = Path.Combine(folder, MoodleFixture.Name(12));
        await File.WriteAllTextAsync(sentinel, "fixture file with the requested name already in use");
        _fixture.Transfers.Clear();
        _testCatalogPicker = () => destination;
        await Click("#chooseLocation");
        await WaitNewLibraryDownloadAsync();
        Check(_fixture.Transfers.SequenceEqual([12]) && (await File.ReadAllTextAsync(sentinel)).StartsWith("fixture file", StringComparison.Ordinal),
            "A normal transfer is still required and the existing file is not overwritten.");
        Console.WriteLine("PASS temporary-preview material is not a formal download; actual numbered path is indexed");
    }

    private async Task PreviewAfterRestartAsync(bool useLocal)
    {
        await WaitForCourse101();
        if (useLocal)
            await WaitJs("state.session.status === 'unavailable'", "offline state after restart");
        await Click("#organizeCourse");
        await WaitJs("state.review && !state.review.scanning && state.review.files.size > 0", "reopened course organizer");
        if (useLocal)
            await WaitLibraryInspectionAsync();
        int row = await ReviewRowIdAsync("101:12");
        _fixture.Transfers.Clear();
        // Let this window take focus before driving its WebView. A previous modal viewer may have
        // just returned focus to the test runner's main window.
        Form.Activate();
        _browser.Focus();
        await CdpAsync("Emulation.setFocusEmulationEnabled", new { enabled = true });
        // Wait for the focused controller's initial resize and paint before sending keyboard input.
        await CdpAsync("Runtime.evaluate", new
        {
            expression = "new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true))))",
            awaitPromise = true
        });
        await Eval<bool>($"document.getElementById('file-{row}').focus(); true;");
        await WaitJs($"document.hasFocus() && document.activeElement.id === 'file-{row}'", "focused preview row");

        async Task OpenFromKeyboardAsync()
        {
            const int shiftModifier = 8; // Chromium Input.dispatchKeyEvent modifier mask.
            await KeyAsync("F10", 121, shiftModifier);
            await WaitJs("!document.getElementById('reviewContextMenu').hidden && document.activeElement.id === 'reviewChangeCategoryAction'",
                "keyboard file menu opens on category action");
            await KeyAsync("ArrowDown", 40);
            await WaitJs("document.activeElement.id === 'reviewPreviewAction'", "arrow key moves from category to preview");
        }

        await OpenFromKeyboardAsync();
        if (useLocal)
        {
            await KeyAsync("Escape", 27);
            await WaitJs($"document.getElementById('reviewContextMenu').hidden && document.activeElement.id === 'file-{row}'",
                "Escape closes the file menu and returns focus to the row");
            Check(_fixture.Transfers.IsEmpty && !Application.OpenForms.OfType<WorkspacePreviewDialog>().Any(),
                "Dismissing the file menu has no preview side effects.");
            await OpenFromKeyboardAsync();
        }
        await KeyAsync("Enter", 13);
        await WaitJs("document.getElementById('reviewContextMenu').hidden", "keyboard activates the preview action");
        await CheckPreviewDialogAsync(useLocal ? "本地课件" : "Moodle 临时预览", useLocal ? EditedPreview : MoodleFixture.Bytes(21));
        Check(useLocal ? _fixture.Transfers.IsEmpty : _fixture.Transfers.SequenceEqual([12]),
            "The original account can read offline after restart; the other account cannot reuse the same key's local copy.");
        Console.WriteLine(useLocal ? "PASS keyboard + offline restart uses the exact previously saved path" :
            "PASS a different account with the same course/module ID cannot read the first account's path");
    }

    private async Task RightClickReviewRowAsync(int row)
    {
        string selector = RowSelector(row, ".file-button");
        await Eval<bool>($"document.querySelector({Js(selector)}).scrollIntoView({{ block: 'center', behavior: 'instant' }}); true;");
        await WaitJs($$"""
            (() => {
                const target = document.querySelector({{Js(selector)}});
                const r = target?.getBoundingClientRect();
                return !!r && target.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2));
            })()
            """, "visible preview hit target");
        await MouseAsync("mouseMoved", selector, right: true);
        await MouseAsync("mousePressed", selector, right: true);
        await MouseAsync("mouseReleased", selector, right: true);
        await WaitJs("!document.getElementById('reviewContextMenu').hidden", "right-click file menu");
    }

    private async Task ChooseReviewPreviewWithMouseAsync()
    {
        const string action = "#reviewPreviewAction";
        await MouseAsync("mouseMoved", action);
        await MouseAsync("mousePressed", action);
        await MouseAsync("mouseReleased", action);
    }

    private async Task CheckPreviewDialogAsync(string titlePrefix, byte[] expected)
    {
        WorkspacePreviewDialog? dialog = null;
        WebView2? viewer = null;
        try
        {
            await WaitUntil(() =>
            {
                dialog = Application.OpenForms.OfType<WorkspacePreviewDialog>().FirstOrDefault();
                if (dialog is null) return false;
                viewer = Descendants(dialog).OfType<WebView2>().FirstOrDefault(control => control.Source?.IsFile == true);
                return viewer is not null && Descendants(dialog).OfType<Label>().All(label => !label.Visible);
            }, "isolated organizer preview");
            Check(dialog!.Text.StartsWith(titlePrefix, StringComparison.Ordinal) && viewer!.CoreWebView2.Profile.IsInPrivateModeEnabled &&
                Descendants(dialog).OfType<Button>().All(button => button.DialogResult != DialogResult.OK), "Correct preview source; no download action.");
            var cached = viewer!.Source.LocalPath;
            Check(File.ReadAllBytes(cached).SequenceEqual(expected), "Preview cache contains the expected bytes.");
            Descendants(dialog).OfType<Button>().Single(button => button.DialogResult == DialogResult.Cancel).PerformClick();
            await WaitUntil(() => dialog.IsDisposed && !File.Exists(cached), "close organizer preview and remove its temporary copy");
        }
        finally { if (dialog is { IsDisposed: false }) dialog.Close(); }
    }
}

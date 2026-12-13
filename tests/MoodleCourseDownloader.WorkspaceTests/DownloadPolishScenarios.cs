using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    internal async Task RunDownloadPolishScenariosAsync()
    {
        string root = AccountPath("download-polish");
        await VerifyExternalPreviewAsync(Path.Combine(root, "apps"));
        await VerifyPreviewCopyLifecycleAsync(Path.Combine(root, "lifecycle"));
        await VerifyWeekAndFixedActionsAsync(Path.Combine(root, "organizer"));
        await VerifyWeekSessionOnlyAsync(Path.Combine(root, "no-saved-account"));
        Console.WriteLine("4/4 download polish scenarios passed (external routing, preview lifecycle, fixed footer and week settings/downloads).");
    }

    private async Task VerifyExternalPreviewAsync(string root)
    {
        var fixture = new MoodleFixture();
        byte[] remote = OfficePreviewFixture.Build(".pptx");
        byte[] local = OfficePreviewFixture.Build(".pptx", extraPart: "docProps/annotations.txt");
        const string documentName = "Untitled slides.pptx";
        fixture.RemoteNames[12] = documentName;
        fixture.SetRemoteVersion(12, "\"pptx\"", remote);
        fixture.SetRemoteVersion(11, "\"pdf\"", MakeVisiblePdf());
        byte[] zipMember = OfficePreviewFixture.Build(".pptx", extraPart: "docProps/member.txt");
        using (var buffer = new MemoryStream())
        {
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            using (var stream = zip.CreateEntry("Slides/Archived slides.pptx").Open()) stream.Write(zipMember);
            fixture.SetRemoteVersion(132, "\"office-zip\"", buffer.ToArray());
        }
        var accountStore = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        var account = accountStore.Add("fixture-first", "fixture-first-pass");
        string original = Path.Combine(root, documentName);
        await File.WriteAllBytesAsync(original, local);
        var library = new CourseLibraryStore(Path.Combine(root, "library"));
        var state = new CourseLibraryState(persist: snapshot => library.Save(account, snapshot));
        Check(state.RecordTemporaryDownloads([new("101:12", original)]), "Seed an in-scope indexed local preview file.");

        var calls = new List<(ProcessStartInfo Start, string Path, byte[] Bytes)>();
        string copies = Path.Combine(root, "temporary previews");
        var external = new ExternalCoursePreview(copies, info =>
        {
            string path = info.UseShellExecute ? info.FileName : info.ArgumentList.Single();
            calls.Add((info, path, File.ReadAllBytes(path)));
        });
        int pickerCount = 0;
        bool cancelNextPicker = false;
        string executable = Environment.ProcessPath!;
        var test = new WorkspaceScenarios(root, null, fixture, accountStore, "preview-apps", CatalogTestTiming with { Background = false },
            pickPreviewApplication: kind =>
            {
                Check(kind == CoursePreviewKind.PowerPoint, "Native selection is for the requested format.");
                ++pickerCount;
                return cancelNextPicker ? null : executable;
            }, externalCoursePreview: external, confirmZipRead: _ => true);
        await RunZipWindowAsync(test, async ui =>
        {
            await ui.WaitForCourse101();
            await ui.Click("#navSettings");
            await ui.WaitJs("document.querySelector('#preview-mode-PowerPoint')?.value === 'SystemDefault'", "preview settings defaults");
            await ui.Click("#previewSettingsSummary");
            Check(await ui.Eval<bool>("$('preview-mode-Pdf').value==='BuiltIn' && $('preview-mode-Image').value==='BuiltIn' && " +
                "!Array.from($('preview-mode-PowerPoint').options).some(o=>o.value==='BuiltIn')"), "No fake built-in Office viewer.");

            await ui.Change("#preview-mode-PowerPoint", "Custom");
            await ui.Click("#preview-save-PowerPoint");
            await ui.WaitJs("$('preview-mode-PowerPoint').value === 'Custom' && !$('preview-save-PowerPoint').disabled && !$('previewSettingsNotice').hidden",
                "native selection saved");
            cancelNextPicker = true;
            await ui.Click("#preview-save-PowerPoint");
            await WaitUntil(() => pickerCount == 2, "replacement picker cancelled");
            await ui.WaitJs("$('preview-mode-PowerPoint').value === 'Custom' && !$('preview-save-PowerPoint').disabled", "cancel retains original custom app");

            await ui.Change("#preview-mode-Pdf", "SystemDefault");
            await ui.Click("#preview-save-Pdf");
            await ui.WaitJs("$('preview-mode-Pdf').value==='SystemDefault' && !$('preview-mode-Pdf').disabled", "system association selected");
            Check(await ui.Eval<bool>("$('previewSettingsDisclosure').open && !$('preferencesDisclosure').open && $('preview-mode-PowerPoint').value === 'Custom'"),
                "Saving one file type keeps its disclosure open and preserves the custom choice of another file type.");
            await ui.Click("#preferencesSummary");
            await ui.Change("#preferenceMode", "All");
            await ui.Click("#savePreferences");
            await ui.WaitJs("$('accountNotice').textContent === '已保存默认学期。'", "default semester save after preview choice");
            var stored = new CoursePreferencesStore(Path.Combine(root, "preferences.json")).Load();
            Check(stored.Mode == StartupCourseFilterMode.All && stored.GetPreviewApplication(CoursePreviewKind.PowerPoint).ExecutablePath == executable &&
                stored.GetPreviewApplication(CoursePreviewKind.Pdf).Mode == CoursePreviewMode.SystemDefault, "Both settings survive a read-back from disk.");

            await ui.Click("#navCourses");
            await ui.WaitForCourse101();
            await ui.Click(".activity-row:has([data-activity='12']) .item-link");
            await WaitUntil(() => calls.Count == 1, "directory preview custom shell-free launch");
            Check(!calls[0].Start.UseShellExecute && calls[0].Start.FileName == executable &&
                calls[0].Start.Arguments.Length == 0 && calls[0].Start.ArgumentList.Single() == calls[0].Path &&
                calls[0].Bytes.SequenceEqual(remote) && calls[0].Path != original && Path.GetExtension(calls[0].Path) == ".pptx",
                "Only a separate validated file is passed as one literal argument to the selected application.");

            await ui.Click(".activity-row:has([data-activity='11']) .item-link");
            await WaitUntil(() => calls.Count == 2, "directory preview Windows association dispatch");
            Check(calls[1].Start is { UseShellExecute: true, Verb: "open" } && calls[1].Start.ArgumentList.Count == 0 &&
                calls[1].Path == calls[1].Start.FileName && Path.GetExtension(calls[1].Path) == ".pdf" &&
                calls[1].Bytes.SequenceEqual(MakeVisiblePdf()), "The shell receives only the validated PDF copy.");

            await ui.Click("#organizeCourse");
            await ui.WaitForReview(4);
            var sent = fixture.Transfers.ToArray();
            await ui.RightClickReviewRowAsync(await ui.ReviewRowIdAsync("101:12"));
            await ui.ChooseReviewPreviewWithMouseAsync();
            await WaitUntil(() => calls.Count == 3, "organizer preview custom launch from local file");
            Check(calls[2].Bytes.SequenceEqual(local) && calls[2].Path != original && fixture.Transfers.SequenceEqual(sent) &&
                File.ReadAllBytes(original).SequenceEqual(local), "Organizer prefers local content and never opens or changes the original.");

            await ui.ClickZipActionAsync("展开 ZIP");
            await ui.WaitJs("!state.review.zipBusy && [...state.review.files.values()].some(f=>f.zipPath==='Slides/Archived slides.pptx')",
                "ZIP expands to an Office member");
            string zipKey = await ui.Eval<string>("[...state.review.files.values()].find(f=>f.fileName==='Archived slides.pptx').key");
            sent = fixture.Transfers.ToArray();
            await ui.RightClickReviewRowAsync(await ui.ReviewRowIdAsync(zipKey));
            await ui.ChooseReviewPreviewWithMouseAsync();
            await WaitUntil(() => calls.Count == 4, "organizer custom launch from ZIP snapshot");
            Check(calls[3].Start.FileName == executable && calls[3].Bytes.SequenceEqual(zipMember) && fixture.Transfers.SequenceEqual(sent),
                "The injected custom viewer receives the Office member, without re-reading the ZIP from Moodle.");

            var gate = fixture.HoldNextBody(11);
            await ui.RightClickReviewRowAsync(await ui.ReviewRowIdAsync("101:11"));
            await ui.ChooseReviewPreviewWithMouseAsync();
            await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await ui.Click("#cancelReviewPreview");
            await gate.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await ui.WaitJs("$('reviewPreviewProgress').hidden", "organizer cancel returns to list");

            await ui.Click("#navCourses");
            var leaving = fixture.HoldNextBody(11);
            await ui.Click(".activity-row:has([data-activity='11']) .item-link");
            await leaving.Started.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await ui.Click("#navSettings");
            await leaving.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Check(calls.Count == 4 && calls.All(call => File.Exists(call.Path) &&
                Path.GetDirectoryName(call.Path) == copies && File.ReadAllText(call.Path + ":Zone.Identifier").Contains("ZoneId=3")),
                "Cancel and view switch launch nothing; handed-off copies remain and retain an untrusted-origin mark.");
        });
        Console.WriteLine("PASS preview settings, native picker/cancel, both entry points, local/ZIP Office previews, exact launch parameters, and view/cancel guards (injected launcher)");
    }

    private static async Task VerifyPreviewCopyLifecycleAsync(string root)
    {
        string? handedOff = null;
        var system = new CoursePreviewApplication(CoursePreviewMode.SystemDefault);
        var valid = new MoodleCourseFileResult(ProbeStatus.Success, "Test.pdf", MakeVisiblePdf(), ".pdf");
        var opener = new ExternalCoursePreview(root, info => handedOff = info.FileName);
        Check(UiStrings.Render(await opener.OpenAsync(valid, system, () => true, default)).Contains("已交给", StringComparison.Ordinal), "Initial preview copied.");
        string expired = handedOff!;
        var locks = new ExternalCoursePreview(root, info => handedOff = info.FileName);
        await locks.OpenAsync(valid, system, () => true, default);
        string inUse = handedOff!;
        string unrelated = Path.Combine(root, $"mcd-preview-{Guid.NewGuid():N}.pdf");
        await File.WriteAllBytesAsync(unrelated, valid.PreviewBytes!);
        foreach (string path in new[] { expired, inUse, unrelated }) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-8));
        using var locked = File.OpenRead(inUse);
        var noAssociation = new ExternalCoursePreview(root, _ => throw new Win32Exception(1155));
        Check(UiStrings.Render(await noAssociation.OpenAsync(valid, system, () => true, default)) == "Windows 无可用默认应用，请在设置中指定。",
            "Missing Windows association is actionable, without switching apps.");
        Check(!File.Exists(expired) && File.Exists(inUse) && File.Exists(unrelated) && Directory.GetFiles(root).Length == 2,
            "Only marked, unlocked expired copies are pruned and the rejected new copy is removed.");

        bool started = false;
        var staged = new ExternalCoursePreview(root, _ => started = true);
        bool checkedAfterStaging = false;
        await staged.OpenAsync(valid, system, () =>
        {
            checkedAfterStaging = Directory.GetFiles(root).Length == 3;
            return false;
        }, default);
        Check(checkedAfterStaging && !started && Directory.GetFiles(root).Length == 2, "Staleness after staging prevents launch and cleans the copy.");
        Check(UiStrings.Render(await staged.OpenAsync(valid with { FileName = "wrong.pptx" }, system, () => true, default)).Contains("扩展名不符", StringComparison.Ordinal) &&
            UiStrings.Render(await staged.OpenAsync(valid, new(CoursePreviewMode.Custom, Path.Combine(root, "does not exist.exe")), () => true, default)).Contains("找不到", StringComparison.Ordinal) &&
            !started, "Spoofed content and missing selected apps never launch.");
        Console.WriteLine("PASS Windows preview copy isolation, post-staging staleness, missing association/app, and ownership-aware cleanup");
    }

    private async Task VerifyWeekAndFixedActionsAsync(string root)
    {
        var fixture = new MoodleFixture { AdditionalPrimaryFiles = 180, PrimarySection = "Week 8" };
        byte[] zip = TestCourseZip("zip-member payload");
        fixture.SetRemoteVersion(132, "\"week-archive\"", zip);
        var store = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        var account = store.Add("fixture-first", "fixture-first-pass");
        var timing = CatalogTestTiming with { Background = false };
        string destination = Path.Combine(root, "saved");
        int folderPicks = 0;
        int zipApprovals = 0;
        var initial = new WorkspaceScenarios(root, null, fixture, store, "week-actions", timing,
            (_, _) => ++folderPicks == 1 ? null : destination, confirmZipRead: _ => { ++zipApprovals; return true; });
        await RunZipWindowAsync(initial, async ui =>
        {
            await ui.WaitForCourse101();
            await ui.Click("#organizeCourse");
            await ui.WaitForReview(182);
            await ui.VerifyFixedDownloadGeometryAsync();
            await WaitUntil(() => folderPicks == 1, "footer mouse invokes the existing location picker");
            await ui.WaitJs("!state.picking", "folder picker closed without transfer");
            Check(fixture.Transfers.IsEmpty, "Fixed footer continues to require confirmation.");

            await ui.Click("#navCourses");
            await ui.Click("#archiveSemester");
            await ui.WaitForReview(183);
            Check(await ui.Eval<bool>("!$('weekCourseField').hidden && !$('downloadWeekPrefix').checked && " +
                "$('weekCourseSelect').value==='101' && $('weekSessionOnly').hidden"), "The multi-course control starts off with a safely owned saved account.");
            const string intentions = "JSON.stringify([...state.review.files.values()].map(f=>[f.id,f.key,f.checked]))";
            string before = await ui.Eval<string>(intentions);
            await ui.Click("#downloadWeekPrefix");
            await ui.WaitJs("$('downloadWeekPrefix').checked && !state.weekRequest && !!document.querySelector('.file-save-name')", "Week 8 setting and name hints");
            Check(before == await ui.Eval<string>(intentions) && fixture.Transfers.IsEmpty && folderPicks == 1,
                "Saving the per-course option does not change item identity, check intent, transfer or picker counts.");
            Check((await ui.RowText("Lecture 2.pdf", ".file-save-name")).Contains("Week8-Lecture 2.pdf"), "Name hint is separate from the Moodle filename.");
            await ui.Change("#weekCourseSelect", "102");
            Check(!await ui.Eval<bool>("$('downloadWeekPrefix').checked") &&
                !await ui.Eval<bool>("[...state.review.files.values()].filter(f => f.courseId === 102).some(f => $('file-'+f.id).querySelector('.file-save-name'))"),
                "Switching courses in one list keeps course 102 off.");

            await ui.ClickZipActionAsync("展开 ZIP");
            await ui.WaitJs("state.review.files.size === 185 && !state.review.zipBusy", "two validated ZIP members in the semester checklist");
            await ui.Eval<bool>("for(const f of state.review.files.values()){const selected = ['Lecture 2.pdf','Lab 7.pdf','Week 8.zip','Lecture Archive.png','Lab 2.png'].includes(f.fileName);" +
                "const c=$('check-'+f.id); if(c.checked!==selected)c.click();} true;");
            await ui.Click("#chooseLocation");
            await ui.WaitStatus("学期归档已生成");
            var outputs = new Dictionary<string, byte[]>
            {
                ["Week8-Lecture 2.pdf"] = MoodleFixture.Bytes(12), ["Week8-Lab 7.pdf"] = MoodleFixture.Bytes(131),
                ["Week 8.zip"] = zip, ["Week8-Lecture Archive.png"] = MoodleFixture.Bytes(21), ["Lab 2.png"] = MoodleFixture.Bytes(21)
            };
            var files = Directory.GetFiles(Path.Combine(destination, "2026-09"), "*", SearchOption.AllDirectories);
            Check(files.Length == outputs.Count && files.All(file => outputs.TryGetValue(Path.GetFileName(file), out var bytes) && File.ReadAllBytes(file).SequenceEqual(bytes)),
                "Normal resources, folder members and expanded ZIP members get their expected names and original bytes; archive and the other course names do not change.");
            using var archived = ZipFile.OpenRead(Path.Combine(destination, "2026-09.zip"));
            Check(archived.Entries.Select(entry => entry.Name).Order().SequenceEqual(outputs.Keys.Order()) && zipApprovals == 1 &&
                fixture.Transfers.Order().SequenceEqual([12, 21, 131, 132]), "Semester archive name unchanged and its ZIP members are not fetched again.");
            var persisted = new CourseLibraryStore(Path.Combine(root, "library")).Load(account)!;
            Check(persisted.GetCourse(101).PrefixDownloadWeek && !persisted.GetCourse(102).PrefixDownloadWeek, "Read per-course switch from the account store.");
        });

        fixture.AdditionalPrimaryFiles = 0;
        await RunCatalogWindowAsync(root, fixture, store, "week-reopen", timing, async ui =>
        {
            await ui.WaitForCourse101();
            await ui.Click("#organizeCourse");
            await ui.WaitJs("state.review && !state.review.scanning && $('downloadWeekPrefix').checked && !state.weekRequest && $('weekCourseField').hidden",
                "the saved account restores the single-course setting after reopening");
        });
        var second = store.Add("fixture-second", "fixture-second-pass");
        store.SetDefault(second);
        await RunCatalogWindowAsync(root, fixture, store, "week-other-account", timing, async ui =>
        {
            await ui.WaitForCourse101();
            await ui.Click("#organizeCourse");
            await ui.WaitForReview(4);
            Check(!await ui.Eval<bool>("$('downloadWeekPrefix').checked || !!document.querySelector('.file-save-name')"), "The other account has the same course ID and still defaults off.");
        });
        Console.WriteLine("PASS fixed footer with the position panel, per-course/DPAPI persistence and five verified filename/byte outputs in the semester archive");
    }

    private async Task VerifyWeekSessionOnlyAsync(string root)
    {
        var fixture = new MoodleFixture();
        var accounts = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        var timing = CatalogTestTiming with { Background = false };
        new SessionStore(Path.Combine(root, "legacy.dpapi")).Save([new("MoodleSession", "fixture-first-0", "/", null, true)]);
        await RunCatalogWindowAsync(root, fixture, accounts, "week-session", timing, async ui =>
        {
            await ui.WaitForCourse101();
            await ui.Click("#organizeCourse");
            await ui.WaitForReview(4);
            Check(await ui.Eval<bool>("!$('weekSessionOnly').hidden && !$('downloadWeekPrefix').checked"), "No saved account starts disabled and shows the session-only note.");
            await ui.Click("#downloadWeekPrefix");
            await ui.WaitJs("!state.weekRequest && $('downloadWeekPrefix').checked && !!document.querySelector('.file-save-name')", "session-only naming applied");
            await ui.Click("#navCourses");
            await ui.Click("#organizeCourse");
            await ui.WaitJs("state.review && !state.review.scanning && $('downloadWeekPrefix').checked", "setting retained in the current window");
        });
        await RunCatalogWindowAsync(root, fixture, accounts, "week-new-session", timing, async ui =>
        {
            await ui.WaitForCourse101();
            await ui.Click("#organizeCourse");
            await ui.WaitForReview(4);
            Check(await ui.Eval<bool>("!$('weekSessionOnly').hidden && !$('downloadWeekPrefix').checked"), "Session-only setting does not survive reopening.");
        });
        Check(fixture.Logins.IsEmpty && fixture.Transfers.IsEmpty && !Directory.Exists(Path.Combine(root, "library")),
            "No saved-account library, credentialed sign-in or transfer was initiated for an unbound preference.");
        Console.WriteLine("PASS unbound week setting is labeled, retained only in-session and never downloads anything by itself");
    }

    private async Task VerifyFixedDownloadGeometryAsync()
    {
        await CdpAsync("Emulation.setFocusEmulationEnabled", new { enabled = true });
        await CdpAsync("Emulation.setEmulatedMedia", new { features = new[] { new { name = "prefers-reduced-motion", value = "no-preference" } } });
        Form.ClientSize = new Size((int)Math.Ceiling(1760 * Form.DeviceDpi / 96d), (int)Math.Ceiling(515 * Form.DeviceDpi / 96d));
        _browser.ZoomFactor = 2;
        await WaitJs("innerHeight < 320 && innerWidth > 760", "short review window");
        string measurement = "[...['chooseLocation','reviewFooter'].map(id=>$(id).getBoundingClientRect().top), innerHeight]";
        double[] first = await Eval<double[]>(measurement);
        await Click("#libraryPanel summary");
        await WaitJs("$('libraryPanel').open && $('libraryLocations').childElementCount > 0", "open download position panel");
        await Eval<bool>("(() => {const last = $('reviewList').querySelector('.review-row:last-child input'); last.focus(); last.scrollIntoView({block:'end',behavior:'instant'}); return true;})()");
        double[] after = await Eval<double[]>(measurement);
        string proof = await Eval<string>("""
            (() => {
                const list = $('reviewList'), scroll = $('reviewScroll'), footer = $('reviewFooter');
                const active = document.activeElement, last = active.getBoundingClientRect(), viewport = scroll.getBoundingClientRect();
                const button = $('chooseLocation'), b = button.getBoundingClientRect();
                const hit = document.elementFromPoint(last.x + last.width / 2, last.y + last.height / 2);
                const buttonHit = document.elementFromPoint(b.x + b.width / 2, b.y + b.height / 2);
                const success = list.scrollTop > 0 && scroll.scrollTop > 0 && !scroll.contains(footer) &&
                    active === list.querySelector('.review-row:last-child input') &&
                    last.top >= viewport.top - 1 && last.bottom <= viewport.bottom + 1 &&
                    hit === active && b.bottom <= innerHeight && button.contains(buttonHit);
                return success ? 'ok' : JSON.stringify({scroll: scroll.scrollTop, list: list.scrollTop, active: active.id,
                    last, viewport, hit: hit?.id, hitTag: hit?.className, buttonHit: buttonHit?.id, b});
            })()
            """);
        Check(first.SequenceEqual(after) && proof == "ok", "Final-row and download geometry: " + proof +
            $"; before [{string.Join(",", first)}] after [{string.Join(",", after)}]");
        Console.WriteLine($"  WebView2 short height {after[2]:F0}px: download top {first[0]:F0}px → {after[0]:F0}px after opening the panel and scrolling to the last row");
        await MouseAsync("mousePressed", "#chooseLocation");
        await MouseAsync("mouseReleased", "#chooseLocation");
        _browser.ZoomFactor = 1;
    }
}

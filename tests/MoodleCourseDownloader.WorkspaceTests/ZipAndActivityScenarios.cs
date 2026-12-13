using System.IO.Compression;
using Microsoft.Web.WebView2.WinForms;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    private WorkspaceScenarios(string root, MoodleFixture fixture, AccountStore store, string profile,
        Func<int, bool> consent, Func<string, string?> localPicker, Func<string, bool> openLocation, string destination)
    {
        _root = root;
        _capture = null;
        _fixture = fixture;
        _accountStore = store;
        Form = new(new MoodleClient(fixture.Open), store, new(AccountPath("legacy.dpapi")), new(AccountPath("preferences.json")),
            () => new DateOnly(2026, 12, 7), (_, _) => destination, AccountPath(profile), new(AccountPath("catalog")),
            CatalogTestTiming with { Background = false }, new(AccountPath("library")), consent, localPicker, openLocation,
            deepRegistry: new(AccountPath("deep-organize")));
        _browser = Form.Controls.OfType<WebView2>().Single();
    }

    internal async Task RunZipAndActivityScenariosAsync()
    {
        string root = AccountPath("zip-activity-scenarios");
        Directory.CreateDirectory(root);
        string destination = Path.Combine(root, "saved");
        string local = Path.Combine(root, "manual.zip");
        byte[] localOriginal = TestCourseZip("local tutorial");
        File.WriteAllBytes(local, localOriginal);
        var store = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        store.Add("fixture-first", "fixture-first-pass");
        var first = store.Load().DefaultAccount!;
        var libraryStore = new CourseLibraryStore(Path.Combine(root, "library"));
        var fixture = new MoodleFixture { ShowForum = true };
        fixture.SetRemoteVersion(132, "\"zip-version-2\"", TestCourseZip("updated Moodle tutorial"));
        int approvals = 0, localPicks = 0;
        bool approved = false;
        var opened = new List<string>();
        async Task Window(string profile, Func<WorkspaceScenarios, Task> action) =>
            await RunZipWindowAsync(new(root, fixture, store, profile,
                count => { Check(count == 1, "Only the missing ZIP should be offered."); ++approvals; return approved; },
                name => { Check(name == "Week 8.zip", "Picker describes the specific ZIP."); ++localPicks; return local; },
                target => { opened.Add(target); return true; }, destination), action);

        await Window("zip-online", async test =>
        {
            await test.WaitForCourse101();
            await test.Click("#organizeCourse");
            await test.WaitForReview(4);
            Check(fixture.Transfers.IsEmpty && fixture.ActivityPageReads.IsEmpty, "Ordinary preparation does not read ZIP or activity bodies.");
            Check(await test.Eval<bool>("document.querySelector('.activity-view-link')?.textContent === '查看 2 项 Moodle 活动' && " +
                "!document.querySelector('.activity-notice p') && " +
                "getComputedStyle(document.querySelector('.activity-view-link')).textDecorationLine.includes('underline')"),
                "The activity count appears on the underlined action, without separate notice prose.");
            await test.Click(".activity-view-link");
            Check(await test.Eval<bool>("document.getElementById('activityDialog').open && " +
                "document.getElementById('activityDialogList').textContent.includes('Announcements') && $('activityDialogHelp').hidden && " +
                "document.querySelectorAll('.activity-dialog-item').length === 2"), "Both cached titles are shown without inventing forum posts.");
            Check(opened.Count == 0 && fixture.ActivityPageReads.IsEmpty, "Opening the list does not navigate to Moodle.");
            await test.Eval<bool>("[...document.querySelectorAll('.activity-dialog-item')].find(b=>b.textContent.includes('Announcements')).click(); true;");
            await WaitUntil(() => opened.Count == 1, "explicit activity navigation");
            Check(new Uri(opened[0]).PathAndQuery == "/mod/forum/view.php?id=16" && fixture.ActivityPageReads.IsEmpty,
                "The explicit click delegates exactly the cached activity URL to the system browser.");
            await test.Click(".activity-notice-close");
            await test.WaitJs("state.review.activityNotices[0].dismissed && !document.querySelector('.activity-notice') && " +
                "!!document.getElementById('activityManualView') && document.getElementById('scanNotice').hidden",
                "dismissal acknowledgement with manual view retained and no legacy duplicate");
            Check(libraryStore.Load(first)?.ActivityNoticeDismissals.ContainsKey(101) == true, "The first account's dismissal is persisted.");

            await test.Click("#expandAllZips");
            await test.WaitJs("!state.review.zipBusy && $('zipNotice').textContent.includes('已取消')", "declined temporary ZIP download");
            Check(approvals == 1 && fixture.Transfers.IsEmpty, "Declining consent cannot issue a ZIP body request.");
            await test.ClickZipActionAsync("指定本地 ZIP");
            await test.WaitJs("!state.review.zipBusy && [...state.review.files.values()].filter(f=>f.zipPath).length===2", "local ZIP members");
            Check(localPicks == 1 && fixture.Transfers.IsEmpty && await test.Eval<bool>("[...state.review.files.values()].some(f=>f.zipState==='Expanded'&&!f.checked) && " +
                "[...state.review.files.values()].filter(f=>f.zipPath).every(f=>f.checked) && " +
                "[...state.review.files.values()].find(f=>f.fileName==='Lecture Archive.png').category==='Lecture' && " +
                "[...state.review.files.values()].find(f=>f.fileName==='Tutorial Archive.txt').category==='Tutorial'"),
                "Expansion adds two independently classified/checkable members and leaves the ZIP optional.");
            string memberKey = await test.Eval<string>("[...state.review.files.values()].find(f=>f.fileName==='Lecture Archive.png').key");
            int member = await test.ReviewRowIdAsync(memberKey);
            await test.RightClickReviewRowAsync(member);
            await test.ChooseReviewPreviewWithMouseAsync();
            await test.CheckPreviewDialogAsync("ZIP 成员快照", MoodleFixture.Bytes(21));
            Check(fixture.Transfers.IsEmpty, "Member preview reads the ZIP snapshot, not its parent Moodle resource.");

            approved = true;
            var gate = fixture.HoldNextBody(132);
            await test.ClickZipActionAsync("重新从 Moodle 读取");
            await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await test.WaitJs("state.review.zipBusy && !document.getElementById('cancelZipExpansion').hidden", "visible expansion cancellation");
            await test.Click("#cancelZipExpansion");
            await gate.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await test.WaitJs("!state.review.zipBusy && $('zipNotice').textContent.includes('已取消')", "cancelled remote ZIP read");
            Check(await test.Eval<bool>($"[...state.review.files.values()].some(f=>f.key==={Js(memberKey)}) && [...state.review.files.values()].filter(f=>f.zipPath).length===2"),
                "Cancellation preserves an already approved complete local snapshot.");
            await test.ClickZipActionAsync("重新从 Moodle 读取");
            await test.WaitJs("!state.review.zipBusy && [...state.review.files.values()].some(f=>f.zipState==='Expanded') && $('zipNotice').textContent.includes('Moodle ZIP 快照')",
                "approved remote ZIP expansion");
            Check(approvals == 3 && fixture.Transfers.SequenceEqual([132, 132]) && await test.Eval<bool>($"[...state.review.files.values()].some(f=>f.key==={Js(memberKey)})"),
                "Only explicitly approved parent ZIP requests were sent; stable member identity survives re-expansion.");
            await test.Eval<bool>("for(const f of state.review.files.values()){const c=document.getElementById('check-'+f.id);if(c.checked!==Boolean(f.zipPath))c.click();} true;");
            await test.Click("#chooseLocation");
            await test.WaitJs("state.view==='downloads' && state.download?.status==='complete' && state.download.savedCount===2", "formal ZIP member save");
            Check(fixture.Transfers.SequenceEqual([132, 132]), "Confirming member saves never requests the parent again.");
            var saved = Directory.GetFiles(destination, "*", SearchOption.AllDirectories);
            Check(saved.Length == 2 && saved.Any(path => Path.GetFileName(path) == "Lecture Archive.png" && Path.GetFileName(Path.GetDirectoryName(path)) == "Lecture" &&
                File.ReadAllBytes(path).SequenceEqual(MoodleFixture.Bytes(21))) && saved.Any(path => Path.GetFileName(path) == "Tutorial Archive.txt" &&
                Path.GetFileName(Path.GetDirectoryName(path)) == "Tutorial" && File.ReadAllText(path) == "updated Moodle tutorial"),
                "Only selected members, exact reviewed bytes, and the correct category directories are saved.");
            Check(File.ReadAllBytes(local).SequenceEqual(localOriginal), "The local original ZIP is retained byte for byte.");
            await test.Click("#navCourses");
            await test.WaitForCourse101();
            await test.Click("#organizeCourse");
            await test.WaitForReview(6);
            Check(await test.Eval<bool>("[...state.review.files.values()].some(f=>f.zipState==='Expanded'&&!f.checked) && !document.querySelector('.activity-notice')") &&
                fixture.Transfers.SequenceEqual([132, 132]), "Reopening in the same identity restores the reviewed ZIP snapshot, keeps original optional and notice dismissed without another transfer.");
        });

        fixture.Offline = true;
        fixture.Metadata.Clear(); fixture.Transfers.Clear(); fixture.Directories.Clear();
        await Window("zip-offline", async test =>
        {
            await test.WaitForCourse101();
            await test.WaitJs("document.getElementById('connectionStatus').textContent==='连接失败'", "offline cache recovery");
            await test.Click("#organizeCourse");
            await test.WaitJs("state.review && !state.review.scanning && state.review.files.size===4", "cached offline review without persisted archive bodies");
            Check(await test.Eval<bool>("state.review.activityNotices[0].dismissed && !document.querySelector('.activity-notice') && " +
                "!!document.getElementById('activityManualView') && [...state.review.files.values()].some(f=>f.zipState==='Available')"),
                "Dismissal is account/subject scoped and durable; archive bodies are deliberately not persisted.");
            await test.Click("#activityManualView");
            Check(await test.Eval<bool>("document.getElementById('activityDialog').open && document.getElementById('activityDialogList').textContent.includes('Announcements')"),
                "After restart the activity titles remain viewable offline even when the notice was closed.");
            await test.Click("#closeActivityDialog");
            await test.ClickZipActionAsync("指定本地 ZIP");
            await test.WaitJs("!state.review.zipBusy && [...state.review.files.values()].filter(f=>f.zipPath).length===2", "offline manual ZIP expansion");
            Check(fixture.Metadata.IsEmpty && fixture.Transfers.IsEmpty && fixture.Directories.IsEmpty && opened.Count == 1,
                "Cache recovery and explicit local expansion do not fetch any activity page or ZIP body.");
        });

        fixture.Offline = false;
        fixture.RenameAssignment = true;
        await Window("zip-activity-changed", async test =>
        {
            await test.WaitForCourse101();
            await test.WaitJs("document.getElementById('connectionStatus').textContent==='已连接'", "online restored account");
            await test.RefreshCoursesAndWaitAsync();
            await test.WaitJs("[...document.querySelectorAll('.course-detail-body .item-link')].some(item=>item.textContent.includes('Updated assignment title'))",
                "renamed cached activity");
            await test.Click("#organizeCourse");
            await test.WaitForReview(4);
            Check(await test.Eval<bool>("!!document.querySelector('.activity-notice') && !state.review.activityNotices[0].dismissed"),
                "A changed activity title changes the signature and reopens the notice.");
            await test.Click(".activity-view-link");
            Check(await test.Eval<bool>("document.querySelector('.activity-dialog-item[data-activity-id=\"14\"]')?.textContent.includes('Updated assignment title')"),
                "The dialog shows the updated cached title, not a stale copy.");
            await test.Click("#closeActivityDialog");
        });
        store.Add("fixture-second", "fixture-second-pass");
        store.SetDefault(store.Load().Accounts.Single(account => account.Username == "fixture-second"));
        fixture.RenameAssignment = false;
        await Window("zip-activity-account", async test =>
        {
            await test.WaitForCourse101();
            await test.Click("#organizeCourse");
            await test.WaitForReview(4);
            Check(await test.Eval<bool>("!!document.querySelector('.activity-notice') && !state.review.activityNotices[0].dismissed && " +
                "[...state.review.files.values()].some(f=>f.zipState==='Available')"),
                "A different account with matching Moodle course and module IDs receives neither the first account's dismissal nor its archive snapshot.");
        });
        Check(fixture.ActivityPageReads.IsEmpty && opened.Count == 1, "No forum or assignment bodies were ever requested; only one deliberate external-navigation dispatch.");
        Console.WriteLine("PASS ZIP/activity WebView2: decline consent, local expansion, preview, cancel, explicit remote refresh, formal save, in-session cache, offline restart, changed activity and account isolation");
    }

    private async Task RunZipWindowAsync(WorkspaceScenarios test, Func<WorkspaceScenarios, Task> action)
    {
        await Task.Yield();
        using var window = test.Form;
        window.ShowInTaskbar = false;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.FormClosed += (_, _) => closed.TrySetResult();
        Exception? failure = null;
        window.Shown += async (_, _) =>
        {
            try
            {
                await WaitUntil(() => test._browser.CoreWebView2?.Source == "https://moodle-workspace.example/index.html" ||
                    window.Controls.OfType<FlowLayoutPanel>().Any(), "ZIP/activity WebView2 navigation");
                Check(test._browser.Visible, "ZIP/activity WebView initialization failed.");
                await action(test);
            }
            catch (Exception error) { failure = error; }
            finally { window.Close(); }
        };
        window.Show();
        await closed.Task;
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private async Task ClickZipActionAsync(string label)
    {
        Check(await Eval<bool>($$"""
            (()=>{const b=[...document.querySelectorAll('.zip-row-actions button')].find(b=>b.textContent==={{Js(label)}});
            if(!b || b.disabled)return false; b.click();return true;})()
            """), "ZIP action unavailable: " + label);
    }

    private static byte[] TestCourseZip(string tutorial)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var image = archive.CreateEntry("Week 8/Lecture Archive.png");
            image.LastWriteTime = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
            using (var stream = image.Open()) stream.Write(MoodleFixture.Bytes(21));
            var text = archive.CreateEntry("Week 8/Tutorial Archive.txt");
            text.LastWriteTime = image.LastWriteTime;
            using (var writer = new StreamWriter(text.Open(), new System.Text.UTF8Encoding(false))) writer.Write(tutorial);
        }
        return output.ToArray();
    }
}

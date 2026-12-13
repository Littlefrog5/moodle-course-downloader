using System.Diagnostics;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    private static readonly WorkspaceCatalogTiming CatalogTestTiming = new(TimeSpan.FromSeconds(3),
        TimeSpan.FromMilliseconds(120), TimeSpan.FromMilliseconds(120), TimeSpan.FromMilliseconds(1000), 40);
    private Func<string?>? _testCatalogPicker;

    internal async Task RunCatalogScenariosAsync()
    {
        string root = AccountPath("catalog-scenarios");
        var store = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        store.Add("fixture-first", "fixture-first-pass");
        var fixture = new MoodleFixture();
        var first = fixture.HoldNextDirectory(102);
        await RunCatalogWindowAsync(root, fixture, store, "online", CatalogTestTiming, async test =>
        {
            await test.PrefetchAndMergeAsync(first);
            await test.PickerAndFolderUpdateAsync();
            await test.CatalogFailureBackoffAsync();
        });

        fixture.Offline = true;
        fixture.Directories.Clear();
        fixture.Metadata.Clear();
        var noBackground = CatalogTestTiming with { Background = false };
        await RunCatalogWindowAsync(root, fixture, store, "offline", noBackground, async test =>
        {
            await test.WaitForCourse101();
            await test.WaitJs("document.getElementById('connectionStatus').textContent === '连接失败' && " +
                "document.getElementById('sessionNotice').textContent.includes('当前为缓存清单。')", "offline cache fallback");
            Check(await test.Eval<bool>("!!document.querySelector('[data-activity=\"15\"]') && !document.querySelector('[data-activity=\"12\"]')"),
                "Restored directory is the last updated revision, including additions and removals.");
            await test.Click("#organizeCourse");
            await test.WaitJs("!document.getElementById('reviewView').hidden && !state.review.scanning && " +
                "document.querySelectorAll('.review-row').length === 4", "offline classified review");
            Check(await test.RowText(MoodleFixture.LongFileName, ".category-cell") == "Assignment" &&
                await test.RowText(MoodleFixture.Name(15), ".category-cell") == "Tutorial" &&
                await test.Eval<bool>("document.getElementById('chooseLocation').disabled") &&
                fixture.Directories.IsEmpty && fixture.Metadata.IsEmpty && fixture.Transfers.IsEmpty,
                "Offline startup restores filenames and manual categories without reading or downloading files.");
            Console.WriteLine("PASS fresh WebView reconnects offline with the last directory, filenames, categories and manual edit; no directory/metadata/transfer reads");
        });

        store.Add("fixture-second", "fixture-second-pass");
        store.SetDefault(store.Load().Accounts.Single(account => account.Username == "fixture-second"));
        await RunCatalogWindowAsync(root, fixture, store, "other-account", noBackground, async test =>
        {
            await test.WaitJs("document.getElementById('accountName').textContent === 'fixture-second' && " +
                "document.getElementById('connectionStatus').textContent === '连接失败'", "other account offline");
            Check(await test.Eval<bool>("!state.courses.length && !state.directories.size && !state.overrides.size && !state.review"),
                "The other account must not see data from course 101 cached by the first account.");
            Console.WriteLine("PASS another default account cannot see cached course 101 or manual changes while offline");
        });
        Console.WriteLine("5/5 background/catalog WebView2 scenarios passed.");
    }

    private async Task RunCatalogWindowAsync(string root, MoodleFixture fixture, AccountStore store, string profile,
        WorkspaceCatalogTiming timing, Func<WorkspaceScenarios, Task> actions)
    {
        await Task.Yield();
        WorkspaceScenarios? test = null;
        test = new(root, null, fixture, store, profile, timing, (_, _) => test!._testCatalogPicker?.Invoke());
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
                    window.Controls.OfType<FlowLayoutPanel>().Any(), "catalog WebView2 navigation");
                Check(test._browser.Visible, "Catalog workspace initialization failed: " +
                    string.Join("; ", Descendants(window).OfType<Label>().Select(label => label.Text)));
                await actions(test);
            }
            catch (Exception error) { failure = error; }
            finally { window.Close(); }
        };
        window.Show();
        await closed.Task;
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private async Task PrefetchAndMergeAsync(MoodleFixture.DirectoryGate first)
    {
        await WaitForCourse101();
        await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(12));
        Check(await Eval<long>("state.courseId") == 101 && _fixture.Metadata.IsEmpty && _fixture.Transfers.IsEmpty,
            "Course B's directory was prefetched with no activity reads before the user left A.");
        await Click(".course-entry[data-course='102']");
        await WaitJs("state.directory?.loading && state.courseId === 102", "foreground joins held prefetch");
        await Task.Delay(200);
        Check(_fixture.Directories.Count(id => id == 102) == 1, "Selecting B while its prefetch is in flight must not issue another read.");
        first.Release.TrySetResult();
        await WaitJs("!!document.querySelector('[data-activity=\"21\"]')", "prefetched secondary directory");
        Check(_fixture.Directories.Count(id => id == 102) == 1 && _fixture.Metadata.IsEmpty && _fixture.Transfers.IsEmpty,
            "Prefetch only touched the directory endpoint.");
        await Click(".course-entry[data-course='101']");
        await WaitForCourse101();
        await Click("#organizeCourse");
        await WaitForReview(4);
        Check(_fixture.Metadata.Order().SequenceEqual([11, 12, 13]) && _fixture.Transfers.IsEmpty,
            "Only explicit organizing completes resource names and folder membership.");
        await Click("#backToCourses");
        _fixture.Directories.Clear();
        _fixture.Metadata.Clear();
        await Click("#organizeCourse");
        await WaitForReview(4);
        Check(_fixture.Directories.IsEmpty && _fixture.Metadata.IsEmpty, "Warm organizer must not fetch the same data again.");
        await Click(RowSelector(2, ".check-target input"));

        var addition = _fixture.HoldNextDirectory(101);
        await addition.Started.Task.WaitAsync(TimeSpan.FromSeconds(14));
        int revision = await Eval<int>("state.review.revision");
        await StartDragAsync(1, "#folderAssignment");
        await WaitJs("document.getElementById('reviewView').dataset.dragging === 'single'", "drag before catalog reply");
        _fixture.AddPrimaryFile = true;
        addition.Release.TrySetResult();
        await WaitJs("state.directories.get(101)?.sections.some(section => section.items.some(item => item.id === 15)) && " +
            "document.getElementById('catalogNoticeText').textContent.includes('新增 1 项')", "new listing and update notice during drag");
        Check(await Eval<int>("state.review.revision") == revision && _fixture.Metadata.IsEmpty && _fixture.Transfers.IsEmpty,
            "The recheck notices a new resource without interrupting the drag or opening the activity.");
        await MouseAsync("mouseReleased", "#folderAssignment");
        await WaitJs($"state.review.revision > {revision} && state.review.files.size === 5", "review merges without manual refresh after drag");
        Check(await Eval<bool>("[...state.review.files.values()].some(file => file.key === '101:15' && " +
            "file.pendingMetadata && file.category === 'Tutorial' && !file.checked) && " +
            "[...state.review.files.values()].some(file => file.key === '101:12' && !file.checked) && " +
            "!!state.review.undo"), "New item is classified from its title, remains unchecked, and previous choices/undo remain intact.");
        Check(await RowText(MoodleFixture.LongFileName, ".category-cell") == "Assignment", "Manual category survives the update.");
        await Click("#scanAction");
        await WaitJs("[...state.review.files.values()].some(file => file.key === '101:15' && " +
            "file.fileName === 'Tutorial 5.pdf' && !file.pendingMetadata && !file.checked)", "explicitly completed new metadata without auto-checking");
        Check(_fixture.Metadata.SequenceEqual([15]) && _fixture.Transfers.IsEmpty, "Only the new resource metadata was fetched after clicking.");
        Console.WriteLine("PASS background B before click, in-flight B=1, warm review reads=0; an added item merges after drag and stays unchecked");
    }

    private async Task PickerAndFolderUpdateAsync()
    {
        _fixture.Metadata.Clear();
        int revision = await Eval<int>("state.review.revision");
        await Click(RowSelector(2, ".check-target input"));
        Check(await Eval<bool>("document.querySelector('#check-2').checked"), "The course resource to be removed is initially checked.");
        var change = _fixture.HoldNextDirectory(101);
        await change.Started.Task.WaitAsync(TimeSpan.FromSeconds(14));
        bool sawHeldRevision = false;
        string destination = AccountPath("must-not-transfer");
        _testCatalogPicker = () =>
        {
            using var picker = new Form { ShowInTaskbar = false, Text = "Fixture destination", Size = new(280, 130) };
            picker.Shown += async (_, _) =>
            {
                try
                {
                    _fixture.RemovePrimaryFile = true;
                    _fixture.FolderRevision = 2;
                    change.Release.TrySetResult();
                    await WaitJs("state.catalogNotice?.folder && !state.directories.get(101)?.sections.some(section => " +
                        "section.items.some(item => item.id === 12))", "folder update while the native picker is active");
                    sawHeldRevision = await Eval<bool>($"state.picking && state.review.revision === {revision} && " +
                        "[...state.review.files.values()].some(file => file.key === '101:12' && file.checked)");
                }
                catch (Exception error) { Console.Error.WriteLine(error); }
                finally { picker.Close(); }
            };
            picker.ShowDialog(Form);
            return destination;
        };
        await Click("#chooseLocation");
        await WaitJs($"state.review?.revision > {revision} && !state.picking && ![...state.review.files.values()].some(file => " +
            "file.key === '101:12') && !document.getElementById('catalogNoticeOpen').hidden", "stale selection rejected after destination picker");
        Check(sawHeldRevision && _fixture.Transfers.IsEmpty && _fixture.Metadata.IsEmpty && !Directory.Exists(destination),
            "Picker held the old list while open, but returning OK must not download removed files or inspect the folder.");
        await Click("#catalogNoticeOpen");
        await WaitForReview(4);
        Check(_fixture.Metadata.SequenceEqual([13]) && _fixture.Transfers.IsEmpty &&
            await RowText(MoodleFixture.LongFileName, ".category-cell") == "Assignment",
            "The update action explicitly refreshes only the changed folder, preserving manual categories.");
        Console.WriteLine("PASS modal picker defers review changes and rejects stale confirmation; the folder is read only after clicking 查看更新");
    }

    private async Task CatalogFailureBackoffAsync()
    {
        _fixture.FailDirectoryFor = 101;
        await WaitUntil(() => _fixture.FailedCatalogChecks.Count >= 2, "two directory failures with backoff");
        var attempts = _fixture.FailedCatalogChecks.ToArray();
        Check(Stopwatch.GetElapsedTime(attempts[0].At, attempts[1].At) >= CatalogTestTiming.Retry,
            "Background failures must not cause rapid retry polling.");
        Check(await Eval<bool>("state.session.status === 'ready' && state.directories.get(101).sections.some(section => " +
            "section.items.some(item => item.id === 15)) && state.review.files.size === 4"),
            "A network failure must not erase the most recent directory or review.");
        _fixture.FailDirectoryFor = 0;
        Console.WriteLine($"PASS failed refresh keeps the last directory and backs off ({Stopwatch.GetElapsedTime(attempts[0].At, attempts[1].At).TotalMilliseconds:0} ms between attempts)");
    }
}

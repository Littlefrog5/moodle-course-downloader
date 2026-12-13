using System.Collections.Concurrent;
using System.Net;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    private const string DeepLecture = "Lecture 2.pdf";
    private const string DeepZipMember = "Lecture Archive.png";
    private static readonly JsonSerializerOptions DeepFixtureJson = new(JsonSerializerDefaults.Web)
    { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal async Task RunDeepOrganizeScenariosAsync(string? legacyCorePath = null)
    {
        await VerifyFirstDeepCreateDuringVersionCheckAsync();
        await VerifyDeepBulkAtLimitAsync();

        string root = AccountPath("deep-scenarios");
        Directory.CreateDirectory(root);
        string accountPath = Path.Combine(root, "accounts.dpapi"), libraryPath = Path.Combine(root, "library");
        string registryPath = Path.Combine(root, "deep-organize"), preferences = Path.Combine(root, "preferences.json");
        string destination = Path.Combine(root, "saved"), zip = Path.Combine(root, "chosen.zip"), imported = Path.Combine(root, "import.json");
        string slot = Path.Combine(destination, "Others");
        Directory.CreateDirectory(slot);
        string original = Path.Combine(slot, MoodleFixture.LongFileName);
        byte[] pdf = "%PDF-1.6\nDeep Organize fixture"u8.ToArray();
        File.WriteAllBytes(original, pdf);
        File.WriteAllBytes(zip, TestCourseZip("deep organize source archive"));
        string originalHash = DeepHash(original), zipHash = DeepHash(zip);

        var accounts = new AccountStore(accountPath);
        accounts.Add("fixture-first", "fixture-first-pass");
        var first = accounts.Load().DefaultAccount!;
        DeepOrganizeScope scope = new(first.Id, first.Revision, true);
        var library = new CourseLibraryStore(libraryPath);
        const string etag = "\"deep-fixture-v1\"";
        var seed = new CourseLibraryState(persist: snap => library.Save(first, snap));
        Check(seed.SetRoot(101, destination) && seed.RecordFile(new("101:11", slot, original, new(StrongETag: etag), originalHash)),
            "Seed a real v1 download record and course location.");
        var baseline = library.Load(first)!;
        var fixture = new MoodleFixture();
        fixture.SetRemoteVersion(11, etag, pdf);
        var registry = new DeepOrganizeRegistry(registryPath);
        var clock = new DeepFixtureClock();
        var clipboard = new List<string>();
        var timing = WorkspaceCatalogTiming.Default with { Background = false };
        string ledger = Path.Combine(registryPath, "private", $"jobs-{first.Id:N}-{first.Revision:N}.dpapi");
        string registryLock = Path.ChangeExtension(ledger, ".lock");
        string savedLibrary = Path.Combine(libraryPath, $"library-{first.Id:N}-{first.Revision:N}.dpapi");
        DeepOrganizeManifest? pendingAfterExit = null, receiptFault = null;
        var requests = new ConcurrentQueue<string>();
        int importPicks = 0;
        bool breakReceipt = false;
        FileStream? deniedReceipt = null;

        async Task Window(string profile, Func<WorkspaceScenarios, Task> scenarios)
        {
            var ui = new WorkspaceScenarios(root, null, fixture, accounts, profile, timing,
                confirmZipRead: _ => throw new InvalidOperationException("Deep Organize must not read a remote ZIP."),
                pickZipArchive: _ => zip, deepRegistry: new(registryPath), deepClock: clock,
                deepResultPicker: () => { importPicks++; return imported; }, deepClipboard: clipboard.Add,
                deepBeforeReceipt: () => { if (breakReceipt) deniedReceipt = File.Open(registryLock, FileMode.Open, FileAccess.Write, FileShare.None); },
                moodleOpen: cookies => new DeepCountingHandler(fixture.Open(cookies), requests));
            try { await RunZipWindowAsync(ui, scenarios); }
            finally { deniedReceipt?.Dispose(); deniedReceipt = null; breakReceipt = false; }
        }

        await Window("deep-progress", async ui =>
        {
            await ui.OpenDeepFixtureReviewAsync();
            await ui.ClickZipActionAsync("指定本地 ZIP");
            await ui.WaitJs("!state.review.zipBusy && [...state.review.files.values()].some(f=>f.fileName==='Lecture Archive.png')", "manual ZIP expansion");
            await ui.WaitJs("state.review.libraryStatus?.checking === false", "fixture source version/local library ready");
            await ui.MarkDeepFixtureAsync(DeepLecture, "check the filename and group");
            await ui.MarkDeepFixtureAsync(DeepZipMember, "identify by original page layout");
            int beforeManualCategory = requests.Count;
            await ui.ChangeDeepFixtureCategoryAsync("Lab 7.pdf", "Tutorial");
            var checks = await ui.DeepDownloadChecksAsync();
            int networkBefore = requests.Count;
            Console.WriteLine("Deep Organize baseline after the manual classification's library refresh: " +
                string.Join(", ", requests.Skip(beforeManualCategory)));
            await ui.OpenDeepPageAsync();

            string jobsRoot = Path.Combine(registryPath, "jobs");
            Directory.CreateDirectory(jobsRoot);
            string unrelatedUserFile = Path.Combine(jobsRoot, "preserve-existing.txt");
            const string unrelatedUserContents = "pre-existing user data";
            await File.WriteAllTextAsync(unrelatedUserFile, unrelatedUserContents);
            await ui.SelectDeepCandidateAsync(MoodleFixture.LongFileName, attach: true);
            using (File.Open(registryLock, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            {
                await ui.Click("#deepCreate");
                await ui.WaitJs("getTextCopy($('deepNotice'))?.key==='deep.notice.registry'", "failed registration reports the registry error");
            }
            // The registry notice can arrive before the host's asynchronous finally finishes cleanup.
            await WaitUntil(() => Directory.EnumerateFileSystemEntries(jobsRoot).SequenceEqual([unrelatedUserFile]),
                "failed registration finishes staged file cleanup");
            string[] filesAfterFailure = Directory.EnumerateFiles(jobsRoot, "*", SearchOption.AllDirectories).ToArray();
            Check(registry.ReadJobs(scope).Count == 0 && filesAfterFailure.SequenceEqual([unrelatedUserFile]) &&
                await File.ReadAllTextAsync(unrelatedUserFile) == unrelatedUserContents,
                "A failed registration removes this attempt's staged attachment and manifest while preserving unrelated user data.");
            await ui.Click("#deepClearSelection");
            Console.WriteLine("PASS failed task registration leaves no staged attachment or task manifest");

            Check(await ui.Eval<bool>("$('navReview').nextElementSibling === $('navDeepOrganize') && $('deepPrompt').readOnly && $('deepCreate').disabled && " +
                "currentDeepCourse().candidates.some(item=>item.reasonCode==='insufficient_evidence') && !currentDeepCourse().candidates.some(item=>item.fileName==='Week 8.zip')"),
                "Sidebar location, automatic uncertain sources, archive guard and explicit selection.");
            await ui.VerifyDeepBulkBelowLimitAsync();
            foreach (string name in new[] { MoodleFixture.LongFileName, DeepLecture, DeepZipMember })
                await ui.SelectDeepCandidateAsync(name, attach: true);
            var job = await ui.CreateDeepFixtureTaskAsync(registry);
            Check(job.Categories.Select(c => c.Id).Contains("Lab") && job.Items.Length == 3 &&
                job.Items.Single(i => i.FileName == DeepLecture) is { Note: "check the filename and group", Attachment: null },
                "Public task represents exactly the selected items and preserves manual notes; a missing copy is not guessed.");
            foreach (var item in job.Items.Where(item => item.Attachment is not null))
                Check(DeepHash(Path.Combine(registry.JobDirectory(job.TaskId), item.Attachment!)) ==
                    (item.FileName == DeepZipMember ? Convert.ToHexString(SHA256.HashData(MoodleFixture.Bytes(21))) : originalHash),
                    "Attachment contains only the verified snapshot bytes.");
            Check(job.Items.Count(item => item.Attachment is not null) == 2 &&
                await ui.Eval<bool>("$('deepReviewRows').textContent.includes('找不到唯一、可验证的本地来源')"),
                "Verified normal and ZIP sources were copied; unavailable attachment reason is shown.");
            string taskPath = Path.Combine(registry.JobDirectory(job.TaskId), "task.json");
            string manifestHash = DeepHash(taskPath), handoff = await File.ReadAllTextAsync(taskPath);
            Check(!handoff.Contains("fixture-first", StringComparison.Ordinal) && !handoff.Contains("moodle.xmum", StringComparison.OrdinalIgnoreCase) &&
                !handoff.Contains(".dpapi", StringComparison.Ordinal) && !handoff.Contains("strongETag", StringComparison.OrdinalIgnoreCase),
                "Only public metadata, not credentials, Moodle URLs or private fields, are in task.json.");
            Console.WriteLine("PASS sidebar/automatic candidates/manual notes/local-only verified attachments and explicitly requested skipped copy");

            const string literalMessage = "<b data-deep-fixture>progress as text</b>";
            WriteDeepStatus(registry, job, 1, "running", 1, literalMessage);
            await ui.WaitJs("currentDeepDetail()?.phase==='Running' && $('deepProgress').value===1", "real progress from status.json");
            Check(await ui.Eval<bool>($"$('deepAgentMessage').textContent === {Js(literalMessage)} && !document.querySelector('[data-deep-fixture]')"),
                "Agent messages are displayed as literal text.");
            await ui.CheckDeepLanguageAsync(job, preferences, clipboard);
            Check(DeepHash(taskPath) == manifestHash, "Language changes never rewrite the handoff manifest.");

            var final = DeepFixtureResult(job, 3, i => i.FileName switch { DeepZipMember => null, DeepLecture => "Assignment", _ => "Tutorial" });
            string status = Path.Combine(registry.JobDirectory(job.TaskId), "status.json"), outcome = Path.Combine(registry.JobDirectory(job.TaskId), "result.json");
            using (var writing = File.Open(status, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                writing.Write("{"u8);
                await ui.WaitJs("currentDeepDetail()?.notice==='deep.protocol.busy' && $('deepProgress').value===1", "partially written response rejected safely");
            }
            WriteDeepAtomic(status, [0xFF, 0xFE, 0xC0]);
            await ui.WaitJs("currentDeepDetail()?.notice==='deep.protocol.format' && $('deepProgress').value===1", "invalid UTF-8 leaves progress unchanged");
            WriteDeepAtomic(status, DeepBytes(new DeepOrganizeStatus(1, Guid.NewGuid(), 2, "running", 2)));
            await ui.WaitJs("currentDeepDetail()?.notice==='deep.protocol.task' && $('deepProgress').value===1", "foreign task is rejected");
            clock.Advance(TimeSpan.FromMinutes(6));
            await ui.WaitJs("!$('deepStale').hidden && currentDeepDetail()?.phase==='Running'", "stale activity is not failure");
            WriteDeepStatus(registry, job, 2, "running", 2);
            await ui.WaitJs("$('deepProgress').value===2 && $('deepStale').hidden && $('deepIssue').hidden", "corrected same seq, heartbeat recovery");
            WriteDeepStatus(registry, job, 1, "running", 0);
            await Task.Delay(1100);
            Check(registry.ReadJobs(scope).Single().LastSequence == 2, "Out of order status was not accepted.");
            WriteDeepStatus(registry, job, 3, "submitted", 3);
            await ui.WaitJs("currentDeepDetail()?.notice==='deep.protocol.pair' && $('deepProgress').value===2", "completion requires a paired result");
            WriteDeepAtomic(outcome, DeepBytes(final with { Items = [final.Items[0], final.Items[0], final.Items[2]] }));
            await ui.WaitJs("currentDeepDetail()?.notice==='deep.protocol.items' && $('deepProgress').value===2", "duplicated and omitted items rejected");
            WriteDeepAtomic(outcome, DeepBytes(final with { Items = final.Items[..2] }));
            await Task.Delay(1100);
            Check(registry.ReadJobs(scope).Single().LastSequence == 2, "Neither duplicate nor short result consumes the submission sequence.");
            var badCategories = final.Items.Select(item => item.CategoryId is not null ? item with { CategoryId = "not-in-task" } : item).ToArray();
            WriteDeepAtomic(outcome, DeepBytes(final with { Items = badCategories }));
            await ui.WaitJs("currentDeepDetail()?.notice==='deep.protocol.category' && $('deepProgress').value===2", "category outside manifest rejected");
            WriteDeepAtomic(outcome, new byte[DeepOrganizeProtocol.MaxResultBytes + 1]);
            await ui.WaitJs("currentDeepDetail()?.notice==='deep.protocol.size' && $('deepProgress').value===2", "oversized response rejected");
            WriteDeepAtomic(outcome, DeepBytes(final with { Seq = 4 }));
            await ui.WaitJs("currentDeepDetail()?.notice==='deep.protocol.pair' && $('deepProgress').value===2", "mismatched valid file seq rejected");
            string libraryBefore = DeepHash(savedLibrary);
            WriteDeepAtomic(outcome, DeepBytes(final));
            await ui.DeepPhaseAsync("Review");
            Check(DeepHash(savedLibrary) == libraryBefore, "Receiving a corrected result does not write the library.");
            Check(requests.Count == networkBefore && fixture.Transfers.IsEmpty,
                "Receiving a corrected result makes zero Moodle requests; added fixture routes: " + string.Join(", ", requests.Skip(networkBefore)));
            Check(await ui.Eval<bool>("$('deepApply').disabled && !document.querySelector('#deepReviewRows input:checked')"),
                "Valid correction reaches review with all recommendations unchecked.");
            Check(await ui.Eval<bool>("$('deepReviewRows').textContent.includes('<b data-deep-fixture>not markup</b>') && !document.querySelector('[data-deep-fixture]')"),
                "Evidence remains literal text.");
            string applyLong = DeepApplySelector(job, MoodleFixture.LongFileName);
            await ui.Click("#deepReviewSelectAll");
            Check(await ui.Eval<bool>("$('deepReviewSelectAll').checked && document.querySelectorAll('#deepReviewRows input:checked').length===2 && !$('deepApply').disabled"),
                "Select all excludes unresolved items and never auto-applies.");
            await ui.Click(applyLong);
            Check(await ui.Eval<bool>("$('deepReviewSelectAll').indeterminate && document.querySelectorAll('#deepReviewRows input:checked').length===1"),
                "Partial selection uses the mixed state.");
            await ui.Click("#deepClearReviewSelection");
            Check(await ui.Eval<bool>("!$('deepReviewSelectAll').checked && !$('deepReviewSelectAll').indeterminate && $('deepApply').disabled"),
                "Clear resets both the selection and the mixed state.");
            await ui.Click("#deepExpandEvidence");
            Check(await ui.Eval<bool>("document.querySelectorAll('#deepReviewRows details[open]').length>0 && !document.querySelector('#deepReviewRows details:not([open])')"), "Expand all evidence.");
            await ui.Click("#deepCollapseEvidence");
            Check(await ui.Eval<bool>("!document.querySelector('#deepReviewRows details[open]')"), "Collapse all evidence.");
            Console.WriteLine("PASS review select all, mixed state, clear and evidence disclosure");
            await ui.Click(applyLong);
            await ui.Eval<bool>($"window.deepFocused = document.querySelector({Js(applyLong)}); deepFocused.focus(); true;");
            WriteDeepAtomic(outcome, DeepBytes(final with { Items = badCategories }));
            using (File.Open(ledger, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await ui.WaitJs("!$('deepRegistryNotice').hidden && $('deepApply').disabled && document.querySelector('#deepReviewRows input:checked')", "registry read failure retains last accepted review and disables writes");
            }
            await ui.WaitJs("$('deepRegistryNotice').hidden && !$('deepApply').disabled", "registry recovery restores controls");
            await ui.Eval<bool>("deepFocused.focus(); true;");
            await Task.Delay(1150);
            Check(await ui.Eval<bool>($"document.querySelector({Js(applyLong)}) === deepFocused && document.activeElement === deepFocused && deepFocused.checked"),
                "Polling an already accepted task, even after the file is replaced, keeps review selection and focus.");
            Console.WriteLine("PASS malformed/locked/oversized/wrong-task/out-of-order/inconsistent responses, timeout recovery, registry retry and stable focus");

            await ui.Click("#deepApply");
            await ui.WaitJs("currentDeepDetail()?.reviewCounts.applied===1", "one of three suggestions applied");
            Check(library.Load(first)!.Overrides["101:11"] == "Tutorial" && !library.Load(first)!.Overrides.ContainsKey("101:12") &&
                await ui.Eval<bool>("currentDeepDetail().reviewCounts.unresolved===1 && currentDeepDetail().reviewCounts.notAdopted===1"),
                "Only the checked recommendation was written; unresolved and unchecked remain unchanged.");
            await ui.Click("#deepBackToReview");
            Check((await ui.DeepDownloadChecksAsync()).SequenceEqual(checks) &&
                await ui.Eval<bool>("state.review.undo.entries.length===1 && state.review.files.get(state.review.undo.entries[0].id).fileName==='Lab 7.pdf'"),
                "The organizer preserved independent download selections and unrelated undo.");
            Check(requests.Count == networkBefore, "Creation, language switching, polling and applying made zero Moodle requests; added fixture routes: " +
                string.Join(", ", requests.Skip(networkBefore)));
            await ui.ChangeDeepFixtureCategoryAsync(DeepLecture, "Lab");
            await ui.OpenDeepPageAsync();
            await ui.Click(DeepApplySelector(job, DeepLecture));
            await ui.Click("#deepApply");
            await ui.WaitJs("currentDeepDetail()?.reviewCounts.conflicts===1 && getTextCopy($('deepNotice')).key==='deep.notice.conflicts'", "manual override wins the conflict");
            Check(await ui.Eval<bool>("$('deepReviewSelectAll').disabled && !$('deepReviewPartial').hidden"), "No eligible rows after conflict and partial adoption.");
            Check(library.Load(first)!.Overrides["101:12"] == "Lab" && await ui.Eval<bool>("!document.querySelector('#deepReviewRows input:checked')"),
                "A conflicting recommendation is not saved and is unchecked for review.");
            await ui.Click("#deepClose");
            await ui.DeepPhaseAsync("Applied");
            Check(await ui.Eval<bool>("currentDeepDetail().reviewCounts.conflicts===1 && currentDeepDetail().reviewCounts.unresolved===1"),
                "Partial adoption is not shown as an all-success result.");
            Console.WriteLine("PASS explicit partial adoption, preserved download selections/undo, manual classification conflict and zero extra Moodle requests");

            await ui.SelectOnlyDeepLectureAsync();
            var cancel = await ui.CreateDeepFixtureTaskAsync(registry);
            Check(cancel.Items is [{ Attachment: null }], "Attachment requests are opt-in and can be removed before a new job.");
            Check(await ui.Eval<bool>("$('deepArchive').hidden && !$('deepHistory').hidden && !$('deepHistory').open"),
                "Pending jobs cannot be archived and history is not loaded on entry.");
            await ui.Click("#deepCancel");
            await ui.DeepPhaseAsync("Cancelled");
            string cancelledPath = Path.Combine(registry.JobDirectory(cancel.TaskId), "task.json");
            byte[] cancelledBytes = File.ReadAllBytes(cancelledPath);
            await ui.Eval<bool>("(sendDeepAction('deepArchive', {journalVersion:'1'}), true)");
            await ui.WaitJs("getTextCopy($('deepNotice'))?.key==='deep.historyFailed'", "stale archive version rejected");
            await ui.Click("#deepArchive");
            await ui.WaitJs($"deep.taskId!=='{cancel.TaskId}' && $('deepHistory').open && $('deepHistorySelect').value==='{cancel.TaskId}' && !$('deepRestore').hidden", "archived job left active list");
            Check(!registry.ReadJobs(scope).Any(entry => entry.Manifest.TaskId == cancel.TaskId) &&
                registry.TryReadArchivedJobs(scope, out var history) && history.Single().Manifest.TaskId == cancel.TaskId &&
                File.ReadAllBytes(cancelledPath).SequenceEqual(cancelledBytes), "Archiving retains the manifest and removes only the active record.");
            await ui.Click("#deepRestore");
            await ui.DeepPhaseAsync("Cancelled");
            await ui.WaitJs($"deep.taskId==='{cancel.TaskId}' && $('deepRestore').hidden && getTextCopy($('deepHistoryStatus'))?.key==='deep.noHistory'", "restored selection and empty history");
            Check(registry.TryReadArchivedJobs(scope, out history) && history.Count == 0 && File.ReadAllBytes(cancelledPath).SequenceEqual(cancelledBytes),
                "Restore does not recreate the task directory.");
            Console.WriteLine("PASS WebView2 archive and restore: stale version rejected, manifest unchanged, history and selection refreshed");
            WriteDeepSubmission(registry, cancel, DeepFixtureResult(cancel, 1, _ => "Assignment"));
            pendingAfterExit = await ui.CreateDeepFixtureTaskAsync(registry);
            Check(cancel.TaskId != pendingAfterExit.TaskId && registry.ReadJobs(scope).Single(item => item.Manifest.TaskId == cancel.TaskId)
                is { Phase: DeepOrganizeTaskPhase.Cancelled, LastSequence: 0, Result: null }, "Late responses to a cancelled task are harmless.");
        });

        var arrived = pendingAfterExit!;
        WriteDeepSubmission(registry, arrived, DeepFixtureResult(arrived, 1, _ => "Assignment"));
        await Window("deep-reopened", async ui =>
        {
            await ui.WaitForCourse101();
            await ui.OpenDeepPageAsync();
            await ui.DeepPhaseAsync("Review");
            await ui.WaitJs("currentDeepCourse()?.id===101 && deepListMatchesReview()", "fresh window hydrates the course locally");
            Check(await ui.Eval<bool>($"currentDeepDetail().taskId==={Js(arrived.TaskId.ToString())} && $('deepApply').disabled && " +
                "!document.querySelector('#deepReviewRows input:checked')") && library.Load(first)!.Overrides["101:12"] == "Lab",
                "A fresh window restores both the cached course and the response without selecting or applying any recommendation.");
            await ui.Click("#deepOpenCourse");
            await ui.WaitForReview(4);
            await ui.MarkDeepFixtureAsync(DeepLecture, "manual import fixture");
            await ui.OpenDeepPageAsync();
            await ui.DeepPhaseAsync("Review");
            await ui.Click("#deepClose");
            await ui.DeepPhaseAsync("Closed");
            await ui.SelectOnlyDeepLectureAsync();
            var job = await ui.CreateDeepFixtureTaskAsync(registry);
            receiptFault = job;
            var result = DeepFixtureResult(job, 1, _ => "Assignment");
            WriteDeepAtomic(imported, DeepBytes(result with { TaskId = arrived.TaskId }));
            await ui.Click("#deepImport");
            await ui.WaitJs("getTextCopy($('deepNotice')).key==='deep.protocol.task' && currentDeepDetail()?.phase==='Pending'", "manual import still binds task ID");
            WriteDeepAtomic(imported, DeepBytes(result));
            await ui.Click("#deepImport");
            await ui.DeepPhaseAsync("Review");
            Check(importPicks == 2 && await ui.Eval<bool>("$('deepImport').hidden && $('deepApply').disabled && $('deepProgress').value===1") &&
                !File.Exists(Path.Combine(registry.JobDirectory(job.TaskId), "status.json")), "Import is explicit and needs no fabricated activity file.");
            Console.WriteLine("PASS cancelled late response rejected, direct submission consumed after reopening, wrong-task check and manual offline import");

            await ui.Click(DeepApplySelector(job, DeepLecture));
            string prior = DeepHash(savedLibrary);
            using (File.Open(savedLibrary, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await ui.Click("#deepApply");
                await ui.WaitJs("getTextCopy($('deepNotice')).key==='deep.notice.saveFailed' && currentDeepDetail()?.phase==='Review'", "actual library replace fails safely");
                Check(DeepHash(savedLibrary) == prior && library.Load(first)!.Overrides["101:12"] == "Lab" &&
                    registry.ReadJobs(scope).Single(item => item.Manifest.TaskId == job.TaskId).ApplyIntent is null &&
                    await ui.Eval<bool>("[...state.review.files.values()].find(f=>f.key==='101:12').category==='Lab'"),
                    "Blocked file replacement leaves original disk bytes, in-memory category and review phase intact.");
            }
            int before = requests.Count;
            breakReceipt = true;
            await ui.Click("#deepApply");
            await ui.DeepPhaseAsync("Uncertain");
            Check(deniedReceipt is not null && library.Load(first)!.Overrides["101:12"] == "Assignment" &&
                registry.ReadJobs(scope).Single(item => item.Manifest.TaskId == job.TaskId) is { Phase: DeepOrganizeTaskPhase.Review, ApplyIntent: not null } &&
                await ui.Eval<bool>("!$('deepUncertain').hidden && $('deepApply').hidden && $('deepClose').textContent==='我已核对，结束任务'") &&
                requests.Count == before, "Receipt I/O failure did not claim success or automatically reapply.");
        });

        string stableLibrary = DeepHash(savedLibrary);
        await Window("deep-receipt-restart", async ui =>
        {
            await ui.WaitForCourse101();
            await ui.OpenDeepPageAsync();
            await ui.DeepPhaseAsync("Uncertain");
            Check(await ui.Eval<bool>($"currentDeepDetail().taskId==={Js(receiptFault!.TaskId.ToString())} && $('deepApply').hidden && " +
                "currentDeepDetail().rows[0].currentCategoryId==='Assignment' && $('deepReviewRows').textContent.includes('当前分类：作业')"),
                "Restart reports the committed value and an uncertain receipt without replay.");
            Check(DeepHash(savedLibrary) == stableLibrary, "Restart never writes for an unresolved intent.");
            await ui.Click("#deepClose");
            await ui.DeepPhaseAsync("UncertainClosed");
            Check(await ui.Eval<bool>("$('deepArchive').hidden"), "Uncertain closures are not eligible for archiving.");
            Check(registry.ReadJobs(scope).Single(item => item.Manifest.TaskId == receiptFault!.TaskId) is
                { IsOpen: false, ApplyIntent: not null } && DeepHash(savedLibrary) == stableLibrary,
                "Explicit closure after review releases the course without applying or discarding the uncertain intent.");
        });
        Console.WriteLine("PASS real file-locked library save failure and registry receipt failure; no replay after reopening");

        accounts.Add("fixture-second", "fixture-second-pass");
        var second = accounts.Load().Accounts.Single(account => account.Username == "fixture-second");
        accounts.SetDefault(second);
        await Window("deep-account-isolation", async ui =>
        {
            // Source can identify the workspace before its deferred script is initialized.
            await ui.WaitJs("document.documentElement?.hasAttribute('data-language-ready') && state.courses.some(c=>c.name.includes('第二账户'))", "different saved account with reused course ID");
            await ui.OpenDeepPageAsync();
            Check(await ui.Eval<bool>("deep.list.jobs.length===0 && $('deepTaskPanel').hidden && $('deepDot').hidden && $('deepPrompt').value===''"),
                "Other Moodle account sees no task, content, path, or active-task indication.");
            Check(registry.ReadJobs(new(second.Id, second.Revision, true)).Count == 0, "Other account's private ledger remains empty.");
        });

        var committed = library.Load(first)!;
        Check(DeepHash(original) == originalHash && DeepHash(zip) == zipHash && Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories).SequenceEqual([original]) &&
            committed.Files.SequenceEqual(baseline.Files) && committed.TemporaryDownloads.SequenceEqual(baseline.TemporaryDownloads) &&
            committed.GetCourse(101).RootDirectory == baseline.GetCourse(101).RootDirectory && fixture.Transfers.IsEmpty,
            "Original material and ZIP SHA-256, path, course folder and download records are unchanged.");
        if (legacyCorePath is not null) VerifyDeepLegacyRead(legacyCorePath, accountPath, libraryPath, savedLibrary, committed);
        Console.WriteLine("PASS account isolation; unchanged original/ZIP SHA-256 and paths, course directory, download records and zero file-body transfers");
        Console.WriteLine("11/11 Deep Organize WebView2 groups passed.");
    }

    private async Task VerifyFirstDeepCreateDuringVersionCheckAsync()
    {
        string root = AccountPath("deep-first-create");
        string destination = Path.Combine(root, "course-files"), registryPath = Path.Combine(root, "deep-organize");
        const int presentFile = 131;
        var fixture = new MoodleFixture { HoldMetadata = presentFile };
        var accounts = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        accounts.Add("fixture-first", "fixture-first-pass");
        var account = accounts.Load().DefaultAccount!;
        DeepOrganizeScope scope = new(account.Id, account.Revision, true);
        var libraries = new CourseLibraryStore(Path.Combine(root, "library"));
        var seed = new CourseLibraryState(persist: snapshot => libraries.Save(account, snapshot));
        string original = Path.Combine(Directory.CreateDirectory(Path.Combine(destination, "Lab")).FullName, MoodleFixture.Name(presentFile));
        byte[] originalBytes = MoodleFixture.Bytes(presentFile);
        await File.WriteAllBytesAsync(original, originalBytes);
        Check(seed.SetRoot(101, destination), "Configure an existing local file, whose remote version check is separate from discovering the review.");
        var registry = new DeepOrganizeRegistry(registryPath);
        var test = new WorkspaceScenarios(root, null, fixture, accounts, "profile", WorkspaceCatalogTiming.Default with { Background = false },
            deepRegistry: registry);
        await RunZipWindowAsync(test, async ui =>
        {
            try
            {
                await ui.WaitForCourse101();
                await ui.Click("#organizeCourse");
                await fixture.MetadataStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await ui.WaitJs("state.view==='review' && !state.review.scanning && state.review.libraryStatus?.checking", "scanned first review with version HEAD held");
                await ui.OpenDeepPageAsync();
                await ui.SelectDeepCandidateAsync(MoodleFixture.LongFileName, attach: false);

                await ui.Eval<bool>("""
                    (() => {
                        const { reviewId, revision } = deep.list, course = currentDeepCourse().id;
                        send('deepCreate', { identityGeneration: deep.generation, reviewId, revision: revision - 1, course,
                            reviewMode: 'metadata', selectedKeys: [...deepCandidateDraft(course).selected], attachmentKeys: [] });
                        return true;
                    })()
                    """);
                await ui.WaitJs("getTextCopy($('deepNotice'))?.key==='deep.notice.selection'", "host rejects stale review revision");
                Check(registry.ReadJobs(scope).Count == 0, "A stale request must not create a task.");
                Check(!fixture.ReleaseMetadata.Task.IsCompleted && !fixture.MetadataCancelled.Task.IsCompleted &&
                    await ui.Eval<bool>("state.review.libraryStatus?.checking && !$('deepCreate').disabled"),
                    "The current selection enables Create while the first remote version request is still held.");

                var job = await ui.CreateDeepFixtureTaskAsync(registry, repeatClick: true);
                Check(!fixture.ReleaseMetadata.Task.IsCompleted && !fixture.MetadataCancelled.Task.IsCompleted && fixture.Transfers.IsEmpty &&
                    registry.ReadJobs(scope).Count == 1 && Directory.EnumerateFiles(registryPath, "task.json", SearchOption.AllDirectories).Count() == 1 &&
                    job.Items is [{ FileName: var name, Attachment: null }] && name == MoodleFixture.LongFileName &&
                    File.ReadAllBytes(original).SequenceEqual(originalBytes),
                    "Before releasing or cancelling the HEAD, repeated clicks must create exactly one metadata-only task from the selected item, with no transfer or local-file change.");
                Console.WriteLine("PASS first deep create: held version HEAD, stale request rejected, two clicks write one matching task.json, no attachments or transfers");
            }
            finally { fixture.ReleaseMetadata.TrySetResult(); }
        });
    }

    private async Task VerifyDeepBulkAtLimitAsync()
    {
        string root = AccountPath("deep-bulk-limit");
        var fixture = new MoodleFixture { AdditionalPrimaryFiles = 36 };
        foreach (int id in Enumerable.Range(41, 36).Append(11).Append(12).Append(131))
            fixture.SetRemoteVersion(id, "\"content-test\"", System.Text.Encoding.UTF8.GetBytes($"%PDF-1.7\nfixture-{id}"));
        bool approve = false;
        var prompts = new List<(int Total, int Missing)>();
        var clipboard = new List<string>();
        var accounts = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        accounts.Add("fixture-first", "fixture-first-pass");
        var account = accounts.Load().DefaultAccount!;
        var registry = new DeepOrganizeRegistry(Path.Combine(root, "deep-organize"));
        var test = new WorkspaceScenarios(root, null, fixture, accounts, "profile", WorkspaceCatalogTiming.Default with { Background = false },
            deepRegistry: registry, deepClipboard: clipboard.Add,
            confirmDeepRead: (total, missing) => { prompts.Add((total, missing)); return approve; });
        await RunZipWindowAsync(test, async ui =>
        {
            await ui.WaitForCourse101();
            await ui.Click("#organizeCourse");
            await ui.WaitJs("state.view==='review' && !state.review.scanning && state.review.files.size>30", "first large course review");
            await ui.OpenDeepPageAsync();
            await ui.WaitJs("currentDeepCourse()?.id===101 && deep.list?.canCreate && currentDeepCourse().candidates.length>deep.list.maxItems",
                "more than one batch of real eligible candidates");
            Check(await ui.Eval<bool>("""
                (() => {
                    const select = $('deepSelectAll'), clear = $('deepClearSelection'), create = $('deepCreate'), rows = $('deepCandidateRows');
                    return select?.textContent==='选满本批（30 项）' && !select.disabled && clear.disabled && create.disabled &&
                        $('deepCreateActions').nextElementSibling===rows && create.getBoundingClientRect().bottom<=window.innerHeight;
                })()
                """), "Bulk controls and Create must be at the top of the long list, with a visible limit instead of an unqualified Select all.");

            string last = await ui.Eval<string>("currentDeepCourse().candidates.at(-1).fileName");
            await ui.SelectDeepCandidateAsync(last, attach: true);
            await ui.Click("#deepSelectAll");
            Check(await ui.Eval<bool>("""
                (() => {
                    const rows = [...$('deepCandidateRows').children], limit = deep.list.maxItems;
                    const checked = rows.filter(row => row.querySelector('.deep-candidate-check').checked);
                    const attachments = rows.filter(row => row.querySelector('.deep-attachment-control input:checked'));
                    return checked.length===limit && checked.slice(0,-1).every((row,i) => row===rows[i]) &&
                        checked.at(-1)===rows.at(-1) && attachments.length===1 && attachments[0]===rows.at(-1) &&
                        $('deepSelectAll').disabled && !$('deepClearSelection').disabled && !$('deepCreate').disabled;
                })()
                """), "Fill in display order up to the cap while retaining the earlier selection and its sole explicit attachment opt-in.");

            await ui.Change("#deepCourseSelect", "102");
            await ui.WaitJs("deep.courseId===102 && $('deepCreate').disabled && $('deepSelectAll').disabled && " +
                "!$('deepCandidateRows').querySelector('.deep-candidate-check:checked')", "first-course selection cannot submit during a switch");
            await ui.Change("#deepCourseSelect", "101");
            await ui.WaitJs("currentDeepCourse()?.id===101 && !state.organizerRequest && !$('deepCreate').disabled && " +
                "$('deepCandidateRows').querySelectorAll('.deep-candidate-check:checked').length===30", "return to the original course with its draft intact");
            await ui.Click("#deepClearSelection");
            Check(await ui.Eval<bool>("$('deepCreate').disabled && $('deepClearSelection').disabled && !deepCandidateDraft(101).attachments.size && " +
                "!$('deepCandidateRows').querySelector('input:checked')"), "Clear prevents Create and resets this course's file and attachment choices.");

            await ui.Click("#navSettings");
            await ui.SetInterfaceLanguageAsync(UiStrings.English);
            await ui.OpenDeepPageAsync();
            await ui.WaitJs("$('deepSelectAll').textContent==='Fill batch (30 items)' && $('deepClearSelection').textContent==='Clear selection' && " +
                "!$('deepSelectAll').disabled", "English capped and clear labels");
            await ui.Click("#deepSelectAll");
            string[] selected = await ui.Eval<string[]>("currentDeepCourse().candidates.filter(item=>deepCandidateDraft(101).selected.has(item.key)).map(item=>item.fileName)");
            DeepOrganizeScope scope = new(account.Id, account.Revision, true);
            Check(registry.ReadJobs(scope).Count == 0, "Bulk selection itself must never create or submit a task.");
            var job = await ui.CreateDeepFixtureTaskAsync(registry);
            Check(selected.Length == DeepOrganizeProtocol.MaxItems && job.Items.Select(item => item.FileName).SequenceEqual(selected) &&
                job.Items.All(item => item.Attachment is null) && fixture.Transfers.IsEmpty, "One capped task contains exactly the selected metadata and no automatic attachments.");
            Console.WriteLine("PASS bulk over limit: top controls, visible 30 cap, prior opt-in preserved, course switch/clear, bilingual labels, exact 30-item task");
            string oldManifest = Path.Combine(registry.JobDirectory(job.TaskId), "task.json");
            string oldHash = DeepHash(oldManifest);
            WriteDeepStatus(registry, job, 2, "failed", 0);
            await ui.WaitJs("currentDeepDetail()?.phase==='Failed' && $('deepCopyPrompt').hidden && !$('deepRetry').hidden", "failed metadata job with 30 missing copies");
            await ui.Click("#deepClearSelection");
            await ui.Click("#deepRetry");
            await ui.WaitJs("$('deepMode').value==='content' && $('deepCreate').disabled && !$('deepAttachAll').checked && deepCandidateDraft(101).selected.size===30", "retry restores selection only");
            await ui.Eval<bool>("send('deepCreate',{identityGeneration:deep.generation,reviewId:deep.list.reviewId,revision:deep.list.revision,course:101,reviewMode:'content',attachAll:true,selectedKeys:[...deepCandidateDraft(101).selected],attachmentKeys:[]});true");
            await ui.WaitJs("getTextCopy($('deepNotice'))?.key==='deep.notice.selection'", "host rejects missing consent keys");
            await ui.Click("#deepAttachAll");
            await ui.Click("#deepCreate");
            await ui.WaitJs("!deep.list.preparing && getTextCopy($('deepNotice'))?.key==='deep.notice.declined' && document.querySelectorAll('.deep-problem:not([hidden])').length===30", "decline leaves no task and explains missing copies");
            Check(prompts.SequenceEqual([(30, 30)]) && fixture.Transfers.IsEmpty && registry.ReadJobs(scope).Count == 1,
                "The 30-file selection alone must not authorize any download.");
            approve = true;
            fixture.FailBodyFor = 45;
            await ui.Click("#deepAttachAll");
            await ui.Click("#deepCreate");
            await ui.WaitJs("!deep.list.preparing && getTextCopy($('deepNotice'))?.key==='deep.notice.incomplete'", "partial GET failure cancels whole task");
            Check(fixture.Transfers.Count > 1 && registry.ReadJobs(scope).Count == 1 &&
                Directory.GetDirectories(Path.GetDirectoryName(registry.JobDirectory(job.TaskId))!).Length == 1,
                "Failed transfer removed only newly staged copies, no partial manifest.");
            fixture.FailBodyFor = 0;
            fixture.Transfers.Clear();
            await ui.Click("#deepAttachAll");
            var full = await ui.CreateDeepFixtureTaskAsync(registry);
            string folder = registry.JobDirectory(full.TaskId);
            var saved = registry.ReadJobs(scope).Single(entry => entry.Manifest.TaskId == full.TaskId);
            Check(full.TaskId != job.TaskId && DeepHash(oldManifest) == oldHash && full.ReviewMode == "content" &&
                full.Items.Select(item => item.FileName).SequenceEqual(selected) && full.Items.All(item => item.Attachment is not null) &&
                fixture.Transfers.Count == 30 && fixture.Transfers.Distinct().Count() == 30 && DeepOrganizeSources.CheckContent(saved, folder),
                "One independent task contains the same 30 documents with verified bytes.");
            await ui.Click("#deepCopyPrompt");
            await ui.WaitJs("getTextCopy($('deepNotice'))?.key==='deep.notice.copied'", "copy complete prompt");
            Check(clipboard.Single().Contains("Never classify from titles", StringComparison.Ordinal), "Full content prompt disallows title-only classification.");
            string firstPath = Path.Combine(folder, full.Items[0].Attachment!);
            var firstBytes = File.ReadAllBytes(firstPath);
            File.WriteAllBytes(firstPath, new byte[firstBytes.Length]);
            await ui.Click("#deepCopyPrompt");
            await ui.WaitJs("getTextCopy($('deepNotice'))?.key==='deep.notice.damaged'", "same-length task copy change blocks handoff");
            Check(clipboard.Count == 1, "Do not recopy a damaged handoff.");
            File.WriteAllBytes(firstPath, firstBytes);
            WriteDeepSubmission(registry, full, DeepFixtureResult(full, 1, _ => "Tutorial"));
            await ui.DeepPhaseAsync("Review");
            await ui.Click(DeepApplySelector(full, selected[0]));
            await ui.Click("#deepApply");
            await ui.WaitJs("currentDeepDetail()?.reviewCounts.applied===1", "confirmed remote snapshot still applies locally");
            Check(fixture.Transfers.Count == 30 && prompts.Count == 3, "No hidden network retrieval on apply.");
            Console.WriteLine("PASS 30 metadata-only -> failed -> restore selection -> decline (0 GET) -> partial failure cleanup -> 30 verified copies, tamper detection and manual apply");
        });
    }

    private async Task VerifyDeepBulkBelowLimitAsync()
    {
        Check(await Eval<bool>("$('deepSelectAll')?.textContent==='全选' && !$('deepSelectAll').disabled && " +
            "$('deepClearSelection').disabled && $('deepCreate').disabled"), "A normal batch offers Select all but cannot create or clear an empty selection.");
        await Click("#deepSelectAll");
        Check(await Eval<bool>("""
            (() => {
                const rows = $('deepCandidateRows');
                return rows.querySelectorAll('.deep-candidate-check:checked').length===currentDeepCourse().candidates.length &&
                    !rows.querySelector('.deep-attachment-control input:checked') && !deep.list.jobs.length &&
                    !$('deepCreate').disabled && $('deepSelectAll').disabled;
            })()
            """), "Select all checks every candidate, no attachment checkbox and no implicit submit.");
        await Click("#deepClearSelection");
        Check(await Eval<bool>("!$('deepCandidateRows').querySelector('input:checked') && !$('deepSelectAll').disabled && " +
            "$('deepClearSelection').disabled && $('deepCreate').disabled"), "Clearing a normal batch restores the empty selection state.");
        Console.WriteLine("PASS bulk below limit: all candidates selected, no attachments or submission, clear returns to empty");
    }

    private async Task OpenDeepFixtureReviewAsync()
    {
        await WaitForCourse101();
        await Click("#organizeCourse");
        await WaitForReview(4);
    }

    private async Task OpenDeepPageAsync()
    {
        await Click("#navDeepOrganize");
        await WaitJs("!$('deepOrganizeView').hidden && deep.list?.hasIdentity && !deep.list.registryUnavailable", "deep organization workspace and loaded identity");
    }

    private async Task DeepPhaseAsync(string phase)
    {
        await WaitJs($"currentDeepDetail()?.phase==={Js(phase)} && !$('deepTaskDetail').hidden", "Deep Organize phase " + phase);
        int step = phase switch { "Pending" or "Running" => 2, "Review" or "Uncertain" => 3, _ => 4 };
        Check(await Eval<bool>($"$('deepSteps').querySelectorAll('[aria-current=step]').length === 1 && $('deepSteps').children[{step - 1}].matches('[aria-current=step]')"), "Step guide reflects " + phase);
    }

    private async Task MarkDeepFixtureAsync(string name, string note)
    {
        await RightClickReviewRowAsync(await Eval<int>($"[...state.review.files.values()].find(f=>f.fileName==={Js(name)}).id"));
        await Click("#reviewDeepMarkAction");
        await Eval<bool>($"$('deepMarkNote').value={Js(note)}; true;");
        await Click("#deepMarkForm button[type=submit]");
        await WaitJs($"!$('deepMarkDialog').open && [...deep.manualNotes.values()].includes({Js(note)})", "manual mark acknowledged");
    }

    private async Task ChangeDeepFixtureCategoryAsync(string name, string category)
    {
        long oldGeneration = await Eval<long>("state.review.libraryStatus?.generation ?? -1");
        await RightClickReviewRowAsync(await Eval<int>($"[...state.review.files.values()].find(f=>f.fileName==={Js(name)}).id"));
        await Click("#reviewChangeCategoryAction");
        await Click($"#reviewCategorySubmenu button[data-category='{category}']");
        // The row is changed optimistically; the host's new generation covers its old remote-version probe.
        await WaitJs($$"""
            state.review.libraryStatus?.generation > {{oldGeneration}} && !state.review.libraryStatus.checking &&
            [...state.review.files.values()].some(f => f.fileName === {{Js(name)}} && f.manual &&
                f.category === {{Js(category)}} && f.libraryStatus?.categoryId === f.category)
            """, "manual fixture category and matching host library refresh");
    }

    private Task<string[]> DeepDownloadChecksAsync() => Eval<string[]>("[...state.review.files.values()].map(f=>`${f.key}:${f.checked}`).sort()");

    private async Task SelectDeepCandidateAsync(string name, bool attach)
    {
        await WaitJs($"currentDeepCourse()?.candidates.some(i=>i.fileName==={Js(name)}) && deep.list.canCreate && !currentDeepCourse().openTask", "selectable candidate " + name);
        if (await Eval<bool>("$('deepMode').value !== 'metadata'")) await Change("#deepMode", "metadata");
        Check(await Eval<bool>($$"""
            (()=>{
                const item=currentDeepCourse().candidates.find(i=>i.fileName==={{Js(name)}});
                const row=[...$('deepCandidateRows').children].find(r=>r.dataset.deepKey===item.key);
                const c=row.querySelector('.deep-candidate-check'), a=row.querySelector('.deep-attachment-control input');
                if(c.disabled || a?.checked) return false;
                if(!c.checked) c.click();
                if({{(attach ? "true" : "false")}}) { if(!a || a.disabled)return false; a.click(); }
                return c.checked;
            })()
            """), "Could not opt into fixture candidate/attachment: " + name);
    }

    private async Task SelectOnlyDeepLectureAsync()
    {
        await WaitJs("deep.list?.canCreate && currentDeepCourse() && !currentDeepCourse().openTask", "course can start another task");
        await Eval<bool>("for(const c of $('deepCandidateRows').querySelectorAll('.deep-candidate-check:checked')) c.click(); true;");
        await SelectDeepCandidateAsync(DeepLecture, attach: false);
    }

    private async Task<DeepOrganizeManifest> CreateDeepFixtureTaskAsync(DeepOrganizeRegistry registry, bool repeatClick = false)
    {
        string previous = await Eval<string>("deep.taskId || ''");
        if (repeatClick)
        {
            Check(await Eval<bool>("""
                (() => {
                    const create = $('deepCreate');
                    if (create.disabled || !create.getClientRects().length) return false;
                    // A fast successful commit can replace the busy notice between two DOM polls.
                    window.duplicateGuard = null;
                    bridge.addEventListener('message', function observeGuard({data: envelope}) {
                        if (envelope.type !== 'deepNotice' || envelope.data.identityGeneration !== deep.generation) return;
                        const key = getTextCopy($('deepNotice'))?.key;
                        if (key !== envelope.data.message.key || !['deep.notice.alreadyOpen', 'deep.notice.busy'].includes(key)) return;
                        window.duplicateGuard = key;
                        bridge.removeEventListener('message', observeGuard);
                    });
                    create.click();
                    create.click();
                    return true;
                })()
                """), "The enabled Create button must accept a click while the HEAD is held.");
            await WaitJs("!!window.duplicateGuard", "native duplicate submission guard");
        }
        else await Click("#deepCreate");
        await WaitJs($"currentDeepDetail()?.phase==='Pending' && deep.taskId!=={Js(previous)}", "new registered task from real create button");
        Check(await Eval<bool>("$('deepSteps').children[1].matches('[aria-current=step]')"), "Pending tasks show the Agent handoff step.");
        Guid taskId = Guid.Parse(await Eval<string>("deep.taskId"));
        string path = Path.Combine(registry.JobDirectory(taskId), "task.json");
        var manifest = JsonSerializer.Deserialize<DeepOrganizeManifest>(await File.ReadAllBytesAsync(path), DeepFixtureJson)!;
        Check(manifest.TaskId == taskId && manifest.SchemaVersion == 1, "Public task manifest was staged in the right directory.");
        return manifest;
    }

    private static string DeepApplySelector(DeepOrganizeManifest job, string name) =>
        $"#deepReviewRows [data-deep-item='{job.Items.Single(item => item.FileName == name).ItemId}'] input";

    private async Task CheckDeepLanguageAsync(DeepOrganizeManifest job, string preferences, List<string> clipboard)
    {
        await CdpAsync("Emulation.setEmulatedMedia", new { features = new[] { new { name = "prefers-reduced-motion", value = "no-preference" } } });
        try { await CheckDisclosureContentMotionAsync("#deepPromptPanel > summary"); }
        finally { await CdpAsync("Emulation.setEmulatedMedia", new { features = Array.Empty<object>() }); }
        Console.WriteLine("PASS Deep Organize prompt disclosure opens and closes with measured content frames");
        await Click("#deepPromptPanel summary");
        var zh = await VerifyPromptCopyAsync("请为这门课", "用中文写理由和依据");
        await Click("#navSettings");
        await SetInterfaceLanguageAsync(UiStrings.English);
        await OpenDeepPageAsync();
        var en = await VerifyPromptCopyAsync("Review the classification", "write reasons and evidence in English");
        await Click("#navSettings");
        using (File.Open(preferences, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Change("#interfaceLanguage", UiStrings.Chinese);
            await WaitJs("document.documentElement.lang==='en' && !$('interfaceLanguage').hasAttribute('aria-busy') && $('languageNotice').textContent.includes('Could not save')", "language save failure during a running task");
            await OpenDeepPageAsync();
            Check(en == await VerifyPromptCopyAsync("Review the classification", "write reasons and evidence in English"), "Failed setting change preserves the exact English prompt.");
        }
        await Click("#navSettings");
        await SetInterfaceLanguageAsync(UiStrings.Chinese);
        await OpenDeepPageAsync();
        Check(zh == await VerifyPromptCopyAsync("请为这门课", "用中文写理由和依据"), "Switching back preserves the original Chinese prompt exactly.");
        Check(await Eval<bool>("currentDeepDetail().phase==='Running' && $('deepProgress').value===1 && " +
            "deepCandidateDraft(101).selected.size===3 && deepCandidateDraft(101).attachments.size===3"), "Settings leave task, running progress, and candidate/attachment checks intact.");
        Console.WriteLine("PASS saved Chinese→English→Chinese, forced save failure, and exact rendered prompt vs captured clipboard input");

        async Task<string> VerifyPromptCopyAsync(string prefix, string requirement)
        {
            await WaitJs($"$('deepPrompt').value.startsWith({Js(prefix)}) && $('deepProgress').value===1", "translated prompt preview");
            string preview = await Eval<string>("$('deepPrompt').value");
            int before = clipboard.Count;
            await Click("#deepCopyPrompt");
            await WaitUntil(() => clipboard.Count > before, "native copy bridge captured text");
            Check(preview == clipboard[^1] && preview.Contains(requirement, StringComparison.Ordinal) && preview.Contains(job.TaskId.ToString(), StringComparison.Ordinal) &&
                preview.Contains("schemaVersion", StringComparison.Ordinal) && preview.Contains("Lecture 2.pdf", StringComparison.Ordinal),
                $"Preview and copy must agree and retain IDs/filenames: preview chars={preview.Length}, copy chars={clipboard[^1].Length}, " +
                $"copy CRs={clipboard[^1].Count(ch => ch == '\r')}, equal after LF normalization={preview == clipboard[^1].ReplaceLineEndings("\n")}, " +
                $"language instruction present={preview.Contains(requirement, StringComparison.Ordinal)}.");
            return preview;
        }
    }

    private static DeepOrganizeResult DeepFixtureResult(DeepOrganizeManifest job, long sequence, Func<DeepOrganizeItem, string?> select) =>
        new(1, job.TaskId, sequence, job.Items.Select(item => select(item) is { } category
            ? new DeepOrganizeResultItem(item.ItemId, "recommend", "Fixture reason", "<b data-deep-fixture>not markup</b>", category)
            : new DeepOrganizeResultItem(item.ItemId, "unresolved", "Cannot be confirmed", "Only the title is available")).ToArray());

    private static void WriteDeepSubmission(DeepOrganizeRegistry registry, DeepOrganizeManifest job, DeepOrganizeResult result)
    {
        WriteDeepAtomic(Path.Combine(registry.JobDirectory(job.TaskId), "result.json"), DeepBytes(result));
        WriteDeepStatus(registry, job, result.Seq, "submitted", job.Items.Length);
    }

    private static void WriteDeepStatus(DeepOrganizeRegistry registry, DeepOrganizeManifest job, long sequence, string phase, int processed, string? message = null) =>
        WriteDeepAtomic(Path.Combine(registry.JobDirectory(job.TaskId), "status.json"), DeepBytes(new DeepOrganizeStatus(1, job.TaskId, sequence, phase, processed, message)));

    private static byte[] DeepBytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, DeepFixtureJson);
    private static string DeepHash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));

    private static void WriteDeepAtomic(string path, byte[] bytes)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, path, overwrite: true);
    }

    private static void VerifyDeepLegacyRead(string corePath, string accountPath, string libraryPath, string storedPath, CourseLibrarySnapshot expected)
    {
        string before = DeepHash(storedPath);
        var context = new AssemblyLoadContext("previous-deep-library-reader", isCollectible: true);
        try
        {
            var assembly = context.LoadFromAssemblyPath(Path.GetFullPath(corePath));
            Type Legacy(Type type) => assembly.GetType(type.FullName!, throwOnError: true)!;
            Type accountType = Legacy(typeof(AccountStore));
            object accountStore = Activator.CreateInstance(accountType, accountPath)!;
            object accounts = accountType.GetMethod("Load")!.Invoke(accountStore, null)!;
            var first = ((System.Collections.IEnumerable)accounts.GetType().GetProperty("Accounts")!.GetValue(accounts)!).Cast<object>()
                .Single(item => (string)item.GetType().GetProperty("Username")!.GetValue(item)! == "fixture-first");
            Type libraryType = Legacy(typeof(CourseLibraryStore));
            object reader = Activator.CreateInstance(libraryType, libraryPath)!;
            object? snapshot = libraryType.GetMethod("Load")!.Invoke(reader, [first]);
            Check(snapshot is not null, "The previous Core can read the new v1 encrypted library without rewriting it.");
            var type = snapshot!.GetType();
            var overrides = (IReadOnlyDictionary<string, string>)type.GetProperty("Overrides")!.GetValue(snapshot)!;
            var record = ((System.Collections.IEnumerable)type.GetProperty("Files")!.GetValue(snapshot)!).Cast<object>().Single();
            object course = type.GetMethod("GetCourse")!.Invoke(snapshot, [101L])!;
            bool categoriesMatch = overrides.Count == expected.Overrides.Count && expected.Overrides.All(pair => overrides.GetValueOrDefault(pair.Key) == pair.Value);
            bool pathMatches = (string)record.GetType().GetProperty("Path")!.GetValue(record)! == expected.Files.Single().Path;
            bool hashMatches = (string)record.GetType().GetProperty("Sha256")!.GetValue(record)! == expected.Files.Single().Sha256;
            bool rootMatches = (string)course.GetType().GetProperty("RootDirectory")!.GetValue(course)! == expected.GetCourse(101).RootDirectory;
            bool diskUnchanged = DeepHash(storedPath) == before;
            Check(categoriesMatch && pathMatches && hashMatches && rootMatches && diskUnchanged,
                $"Legacy Core v1 read: overrides={categoriesMatch}, download path={pathMatches}, record hash={hashMatches}, root={rootMatches}, disk unchanged={diskUnchanged}.");
            Console.WriteLine("PASS previous release Core loaded new v1 overrides, original path/hash and root read-only");
        }
        finally { context.Unload(); }
    }

    private sealed class DeepCountingHandler(HttpMessageHandler inner, ConcurrentQueue<string> requests) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            requests.Enqueue($"{request.Method} {request.RequestUri?.AbsolutePath}");
            return base.SendAsync(request, token);
        }
    }

    private sealed class DeepFixtureClock : TimeProvider
    {
        private long _ticks = new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero).Ticks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        internal void Advance(TimeSpan time) => Interlocked.Add(ref _ticks, time.Ticks);
    }
}

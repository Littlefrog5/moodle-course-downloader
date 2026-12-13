using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    private async Task VerifyDeepCourseCacheAsync(string root, MoodleFixture fixture, AccountStore store, WorkspaceCatalogTiming timing)
    {
        const string lectureNote = "first course scope fixture", folderNote = "folder revision fixture", labNote = "second course scope fixture";
        var registry = new DeepOrganizeRegistry(Path.Combine(root, "deep-organize"));
        string taskId = "";
        static string HasNote(string note) => $"currentDeepCourse()?.candidates.some(item=>item.note==={Js(note)})";
        await RunCatalogWindowAsync(root, fixture, store, "deep-cache-prime", timing, async ui =>
        {
            await ui.WaitForCourse101();
            await ui.OpenDeepPageAsync();
            await ui.WaitJs(HasNote(lectureNote), "A mark restored in another online window from the catalog");
            await ui.Click("#deepBackToReview");
            await ui.WaitForReview(4);
            await ui.MarkDeepFixtureAsync(MoodleFixture.Name(131), folderNote);
            await ui.OpenDeepPageAsync();
            await ui.SelectDeepCandidateAsync(DeepLecture, attach: true); // Leave a draft attachment opt-in on A.
            await ui.Change("#deepCourseSelect", "102");
            await ui.WaitJs(HasNote(labNote), "B mark restored independently from A");
            await ui.SelectDeepCandidateAsync(MoodleFixture.Name(21), attach: false);
            taskId = (await ui.CreateDeepFixtureTaskAsync(registry)).TaskId.ToString();
        });

        fixture.Offline = true;
        fixture.Directories.Clear();
        fixture.Metadata.Clear();
        fixture.Transfers.Clear();
        await RunCatalogWindowAsync(root, fixture, store, "deep-cache-offline", timing, async ui =>
        {
            await ui.WaitForCourse101();
            await ui.WaitJs("state.session.status === 'unavailable' && !canUseMoodle()", "saved identity when Moodle is offline");
            await ui.OpenDeepPageAsync();
            await ui.WaitJs($"{HasNote(lectureNote)} && {HasNote(folderNote)} && currentDeepDetail()?.taskId==={Js(taskId)}",
                "cached rows and independent pending job after offline restart");
            Check(await ui.Eval<bool>("$('deepOpenCandidateCourse').hidden && $('deepCreate').disabled && " +
                "!document.querySelector('#deepCandidateRows input:checked') && currentDeepDetail().phase==='Pending'"),
                "Draft file and attachment consent must not survive restart; the already-created job must survive.");
            await ui.Click("[data-deep-focus='101:12:note']");
            await ui.WaitJs($"$('deepMarkDialog').open && $('deepMarkNote').value==={Js(lectureNote)} && !$('deepRemoveMark').hidden",
                "offline saved note is editable");
            await ui.Click("#deepMarkCancel");
            await ui.Change("#deepCourseSelect", "102");
            await ui.WaitJs($"{HasNote(labNote)} && currentDeepDetail()?.taskId==={Js(taskId)}", "offline switch to B with same pending job");
            await ui.Change("#deepCourseSelect", "101");
            await ui.WaitJs($"state.view==='deep' && {HasNote(lectureNote)} && {HasNote(folderNote)} && currentDeepDetail()?.taskId==={Js(taskId)}",
                "offline switch back to A with job undisturbed");
            Check(fixture.Directories.IsEmpty && fixture.Metadata.IsEmpty && fixture.Transfers.IsEmpty,
                "Repeated course switches after offline restart must not request directories, metadata or file bodies.");
            Console.WriteLine("PASS restart offline: A/B notes, independent pending task, no saved attachment consent; directory=0, metadata=0, transfers=0");
        });

        fixture.Offline = false;
        fixture.FolderRevision = 7; // Same displayed filename and identity, changed Moodle activity revision.
        fixture.Metadata.Clear();
        await RunCatalogWindowAsync(root, fixture, store, "deep-cache-updated", timing, async ui =>
        {
            await ui.WaitForCourse101();
            await ui.RefreshCoursesAndWaitAsync();
            await ui.OpenDeepPageAsync();
            await ui.WaitJs("!$('deepOpenCandidateCourse').hidden && !$('deepOpenCandidateCourse').disabled", "explicit refresh invalidated old metadata");
            await ui.Click("#deepOpenCandidateCourse");
            await ui.WaitJs($"state.view==='deep' && {HasNote(lectureNote)} && !currentDeepCourse().needsLoad && !state.review.scanning && " +
                "[...state.review.files.values()].some(file=>file.fileName==='Lab 7.pdf' && !file.pendingMetadata)", "changed source scanned and unaffected mark restored");
            Check(await ui.Eval<bool>($"!({HasNote(folderNote)}) && ![...deep.manualNotes.values()].includes({Js(folderNote)}) && currentDeepDetail()?.taskId==={Js(taskId)}") &&
                fixture.Metadata.Contains(13) && fixture.Transfers.IsEmpty,
                "Updated activity revision invalidates only its mark even when the filename is unchanged; no course file was downloaded.");
            Console.WriteLine("PASS Moodle source update: changed folder mark expired, unchanged lecture mark and job intact, no file transfers");
        });

        store.Add("fixture-second", "fixture-second-pass");
        store.SetDefault(store.Load().Accounts.Single(account => account.Username == "fixture-second"));
        await RunCatalogWindowAsync(root, fixture, store, "deep-cache-other-account", timing, async ui =>
        {
            await ui.OpenDeepFixtureReviewAsync();
            await ui.OpenDeepPageAsync();
            await ui.WaitJs("currentDeepCourse()?.id===101 && deep.list.canCreate", "another saved account reviewing overlapping source IDs");
            Check(await ui.Eval<bool>("deep.list.jobs.length===0 && deep.manualNotes.size===0 && currentDeepCourse().candidates.every(item=>item.note==null)"),
                "A different account cannot see the first account's marks or jobs even when course and file IDs are shared.");
            Console.WriteLine("PASS restart with different saved account: marks and task history isolated");
        });
    }
}

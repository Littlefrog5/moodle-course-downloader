namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    private Task SearchAsync(string id, string query) => Eval<bool>($$"""
        (() => {
            const field = $({{Js(id)}});
            field.value = {{Js(query)}};
            field.dispatchEvent(new Event('input', {bubbles:true}));
            return true;
        })()
        """);

    private async Task CheckCourseSearchAsync()
    {
        int reads = _fixture.Directories.Count;
        await KeyAsync("f", 70, modifiers: 2);
        Check(await Eval<bool>("document.activeElement === $('courseSearch')"), "Ctrl+F focuses the course search.");
        await SearchAsync("courseSearch", "１０２ 2026");
        Check(await Eval<bool>("$('courseList').childElementCount === 1 && $('courseList').firstElementChild.dataset.course === '102' && state.courseId === 101 && !$('courseDetail').getClientRects().length"), "Search narrows the term without changing courses.");
        await SearchAsync("courseSearch", "103");
        Check(await Eval<bool>("!!$('courseList').querySelector('.plain-empty')"), "Search respects the semester filter.");
        await SearchAsync("courseSearch", "");
        Check(await Eval<bool>("$('courseList').childElementCount === 2 && $('courseDetail').getClientRects().length > 0") && reads == _fixture.Directories.Count,
            "Local search makes no directory requests and restores the selected course.");
        Console.WriteLine("PASS local course search: Ctrl+F, Unicode normalization, term and selection isolation");
    }

    private async Task CheckReviewSearchAsync()
    {
        await KeyAsync("f", 70, modifiers: 2);
        Check(await Eval<bool>("document.activeElement === $('reviewSearch')"), "Ctrl+F focuses the review search.");
        await Click("#reviewList .file-disclosure summary");
        Check(await Eval<bool>("!!$('reviewList').querySelector('.file-disclosure[open]') && !state.review.picked.size"), "Showing a long filename does not pick the row.");
        await SearchAsync("reviewSearch", "实践资料 LAB");
        Check(await Eval<bool>("$('reviewList').childElementCount === 1 && $('reviewList').querySelector('.file-name').textContent === 'Lab 7.pdf' && getTextCopy($('outsideCount')).args[0] === 3 && !$('outsideSelection').hidden"), "Folder and file match with three selected files outside the search.");
        await Click("#selectMoveRows");
        await Click("#toggleDownloadChecks");
        Check(await Eval<bool>("state.review.picked.size === 1 && reviewDownloadSelection(state.review).selected.length === 3 && !$('reviewList').querySelector('input').checked"), "Bulk selection changes only visible checks, independently from classification picks.");
        await Click("#toggleDownloadChecks");
        await Change("#reviewFilter", "Lecture");
        Check(await Eval<bool>("!state.review.picked.size && !!$('reviewList').querySelector('.plain-empty') && !$('outsideSelection').hidden"), "Search intersects filters without losing download intent.");
        await Click("#showAllFiles");
        Check(await Eval<bool>("$('reviewList').querySelectorAll('input:checked').length === 4 && !$('reviewSearch').value && $('outsideSelection').hidden && $('reviewFilter').value === 'all'"), "Show all clears both filters and preserves checks.");
        Console.WriteLine("PASS material search: context, filters, visible-only selection, hidden downloads, disclosures and clear");
    }

    internal async Task CaptureWorkspaceAsync()
    {
        string output = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "visual")).FullName;
        await StartupAndFiltersAsync();
        await CdpAsync("Emulation.setEmulatedMedia", new { features = new[] { new { name = "prefers-reduced-motion", value = "reduce" } } });
        await CdpAsync("Emulation.setDeviceMetricsOverride", new { width = 1240, height = 800, deviceScaleFactor = 1, mobile = false });
        async Task Capture(string name)
        {
            await Task.Delay(220);
            await CaptureFirstRunAsync(output, name + ".png");
        }
        await Capture("courses");
        await CheckCourseSearchAsync();
        await Click("#organizeCourse");
        await WaitForReview(4);
        await Capture("review");
        await CheckReviewSearchAsync();
        await SearchAsync("reviewSearch", "Lab");
        await Capture("search");
        await SetReviewLanguageAsync("en");
        await CdpAsync("Emulation.setDeviceMetricsOverride", new { width = 350, height = 255, deviceScaleFactor = 1, mobile = false });
        await WaitJs("innerWidth === 350 && innerHeight === 255 && !$('outsideSelection').hidden", "narrow English filtered review");
        await VerifyReviewDockAsync();
        await Capture("search-narrow");
        Check(await Eval<bool>("$('reviewScroll').clientHeight > 0 && $('reviewFooter').scrollWidth <= $('reviewFooter').clientWidth + 1"),
            "The hidden selection notice fits without displacing the review or download controls.");
        await Click("#showAllFiles");
        Check(await Eval<bool>("$('outsideSelection').hidden && $('reviewList').querySelectorAll('input:checked').length === 4"),
            "Show all works at 350 x 255 in English.");
        await CdpAsync("Emulation.setDeviceMetricsOverride", new { width = 1240, height = 800, deviceScaleFactor = 1, mobile = false });
        await SetReviewLanguageAsync("zh-Hans");
        Console.WriteLine("PASS filtered English review at 350x255: fixed download action, hidden selection and show all");
        await Click("#navDeepOrganize");
        await WaitJs("currentDeepCourse()?.id === 101 && !$('deepCreateActions').hidden", "deep candidates");
        await Capture("deep");
        Check(await Eval<bool>("$('deepSteps').firstElementChild.getAttribute('aria-current') === 'step'"), "Guide starts with file selection.");
        await Click("#navDownloads");
        Check(await Eval<bool>("""
            (() => {
                state.download = {status:'running', title:state.courses[0].name}; renderDownload();
                updateTransferProgress({stage:'Downloading',completed:1,total:4,currentItem:'Lecture 2.pdf'});
                const good = $('transferPercent').textContent === '25%' && $('transferProgress').position === 0.25;
                updateTransferProgress({stage:'Downloading',completed:29,total:100,currentItem:''});
                if ($('transferPercent').textContent !== '29%') return false;
                updateTransferProgress({stage:'Downloading',completed:0,total:0,currentItem:''});
                return good && !$('transferPercent').textContent && $('transferProgress').position === -1;
            })()
            """), "Known count has a percentage; unknown count remains indeterminate.");
        await Eval<bool>("""
            state.download = {status:'complete', title:state.courses[0].name, savedCount:16, remainingFiles:1,
                canRetry:true, destination:'D:\\Courses\\2026\\Algorithms', failures:[{item:'Lecture 2.pdf',reason:L('download.readFailed')}]};
            renderDownload(); true;
            """);
        await Capture("downloads");
        Check(await Eval<bool>("!!$('downloadCard').querySelector('.transfer-failures[open]') && !!$('retryDownload')"), "Small failure groups and retry are immediately accessible.");
        await Eval<bool>("state.download=null; renderDownload(); true;");
        await CdpAsync("Emulation.clearDeviceMetricsOverride", new { });
        Console.WriteLine("PASS WebView2 captures: courses, review, deep, sample transfer result");
    }
}

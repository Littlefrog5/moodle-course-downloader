using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    internal async Task RunPreviewAndScrollScenariosAsync()
    {
        string root = AccountPath("preview-scroll-scenarios");
        var timing = CatalogTestTiming with { Background = false };
        var failures = new List<Exception>();
        foreach (var (name, action) in new (string, Func<WorkspaceScenarios, Task>)[]
        {
            ("preview-pixels", test => test.VisiblePreviewsAsync()),
            ("wheel-scroll", test => test.ScrollAndRespondAsync()),
            ("preview-during-refresh", test => test.PreviewDuringRefreshAsync())
        })
        {
            string scenarioRoot = Path.Combine(root, name);
            var store = new AccountStore(Path.Combine(scenarioRoot, "accounts.dpapi"));
            store.Add("fixture-first", "fixture-first-pass");
            var fixture = name == "wheel-scroll" ? new MoodleFixture { AdditionalPrimaryFiles = 180, HoldMetadata = 46 } : new MoodleFixture();
            fixture.SetRemoteVersion(12, "\"visible-pdf\"", MakeVisiblePdf());
            try { await RunCatalogWindowAsync(scenarioRoot, fixture, store, "profile", timing, action); }
            catch (Exception error) { failures.Add(new InvalidOperationException(name, error)); }
        }
        if (failures.Count > 0) throw new AggregateException(failures);
        Console.WriteLine("3/3 preview and wheel regressions passed.");
    }

    private async Task VisiblePreviewsAsync()
    {
        await WaitForCourse101();
        await Click(".activity-row:has([data-activity='12']) .item-link");
        await AssertVisiblePreviewAsync(".pdf", awaitPdf: true);
        Console.WriteLine("PASS course PDF renders its colored page");

        await Click(".course-entry[data-course='102']");
        await WaitJs("!!document.querySelector('[data-activity=\"21\"]')", "image fixture directory");
        await Click(".activity-row:has([data-activity='21']) .item-link");
        await AssertVisiblePreviewAsync(".png", awaitPdf: false);
        Console.WriteLine("PASS course PNG decodes and displays");

        await Click(".course-entry[data-course='101']");
        await WaitForCourse101();
        await Click("#organizeCourse");
        await WaitJs("state.review && !state.review.scanning", "organized preview fixture");
        int row = await ReviewRowIdAsync("101:12");
        _fixture.FailBodyFor = 12;
        try
        {
            await RightClickReviewRowAsync(row);
            await ChooseReviewPreviewWithMouseAsync();
            await WaitJs("document.getElementById('reviewPreviewProgress').hidden && document.getElementById('toast').textContent.includes('无法打开预览')",
                "failed preview settles the organizer and reports an error");
            Check(!Application.OpenForms.OfType<WorkspacePreviewDialog>().Any(), "A failed transfer must not leave a modal window.");
        }
        finally { _fixture.FailBodyFor = 0; }
        await RightClickReviewRowAsync(row);
        await ChooseReviewPreviewWithMouseAsync();
        await AssertVisiblePreviewAsync(".pdf", awaitPdf: true);
        Check(await Eval<bool>("state.view === 'review' && document.getElementById('reviewPreviewProgress').hidden"), "Return to the same organizer after retry.");
        Console.WriteLine("PASS failed organizer preview can be retried and displays the actual PDF");
    }

    private async Task PreviewDuringRefreshAsync()
    {
        const string pdfButton = ".activity-row:has([data-activity='12']) .item-link";
        await WaitForCourse101();
        await WaitJs("state.session.status === 'ready'", "ready fixture before refreshing");
        var held = _fixture.HoldNextDirectory(101);
        _fixture.Transfers.Clear();
        await Click("#refresh");
        try
        {
            await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await WaitJs("state.session.status === 'loading'", "visible cached directory during refresh");
            await Click(pdfButton);
            await WaitJs("!document.getElementById('toast').hidden && document.getElementById('toast').textContent === '连接 Moodle 后自动打开预览…'",
                "the preview click is acknowledged while the directory refresh is pending");
            Check(_fixture.Transfers.IsEmpty && !Application.OpenForms.OfType<WorkspacePreviewDialog>().Any(),
                "Preview waits for the current refresh rather than using the previous session.");
        }
        finally { held.Release.TrySetResult(); }
        await AssertVisiblePreviewAsync(".pdf", awaitPdf: true);
        Check(_fixture.Transfers.SequenceEqual([12]), "The original click opens exactly one file after connecting.");

        _fixture.Offline = true;
        try
        {
            await Click("#refresh");
            await WaitJs("state.session.status === 'unavailable'", "fixture offline with a cached directory");
            await Click(pdfButton);
            await WaitJs("document.getElementById('toast').textContent.includes('未连接 Moodle') && !document.getElementById('toast').hidden",
                "an unavailable online preview gives a reason");
            Check(!Application.OpenForms.OfType<WorkspacePreviewDialog>().Any() && _fixture.Transfers.SequenceEqual([12]),
                "An offline click does not attempt another transfer.");
        }
        finally { _fixture.Offline = false; }

        await Click("#refresh");
        await WaitJs("state.session.status === 'ready'", "reconnected fixture");
        var oldCourse = _fixture.HoldNextDirectory(101);
        await Click("#refresh");
        try
        {
            await oldCourse.Started.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await Click(pdfButton);
            await WaitJs("state.pendingCoursePreview?.activity === 12", "queued preview before switching courses");
            await Click(".course-entry[data-course='102']");
            await WaitJs("state.courseId === 102 && !state.pendingCoursePreview", "course switch clears queued preview");
        }
        finally { oldCourse.Release.TrySetResult(); }
        await WaitJs("state.session.status === 'ready' && !!document.querySelector('[data-activity=\"21\"]')", "new course stays selected after reconnecting");
        Check(_fixture.Transfers.SequenceEqual([12]) && !Application.OpenForms.OfType<WorkspacePreviewDialog>().Any(),
            "Switching courses must not open the queued file from the previous course.");
        Console.WriteLine("PASS a course preview waits for refresh, explains offline state and cancels on course switch");
    }

    private static async Task AssertVisiblePreviewAsync(string extension, bool awaitPdf)
    {
        WorkspacePreviewDialog? dialog = null;
        string? path = null;
        try
        {
            await WaitUntil(() => (dialog = Application.OpenForms.OfType<WorkspacePreviewDialog>().FirstOrDefault()) is not null,
                extension + " native preview dialog");
            var viewer = Descendants(dialog!).OfType<WebView2>().Single();
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(24))
            {
                if (viewer.CoreWebView2 is { } core && viewer.Source is { IsFile: true } source && viewer.Visible &&
                    Descendants(dialog!).OfType<Label>().All(label => !label.Visible))
                {
                    path = source.LocalPath;
                    Check(Path.GetExtension(path) == extension && core.Profile.IsInPrivateModeEnabled,
                        "Preview uses a private viewer with the expected format.");
                    if (awaitPdf ? await HasVisiblePdfPageAsync(core) : await ImageDecodedAsync(core))
                    {
                        Descendants(dialog!).OfType<Button>().Single(button => button.DialogResult == DialogResult.Cancel).PerformClick();
                        await WaitUntil(() => dialog!.IsDisposed && !File.Exists(path), extension + " preview temporary file cleanup");
                        return;
                    }
                }
                // Await a navigation or PDF paint, rather than assuming a loaded source implies visible content.
                await Task.Delay(130);
            }
            string notice = string.Join("; ", Descendants(dialog!).OfType<Label>().Where(label => label.Visible).Select(label => label.Text));
            throw new InvalidOperationException($"{extension} content did not render; viewer visible={viewer.Visible}, source scheme={viewer.Source?.Scheme ?? "none"}, notice={notice}");
        }
        finally { if (dialog is { IsDisposed: false }) dialog.Close(); }
    }

    private static async Task<bool> ImageDecodedAsync(CoreWebView2 core)
    {
        var result = await core.ExecuteScriptWithResultAsync("document.images.length === 1 && document.images[0].naturalWidth > 0 && document.images[0].naturalHeight > 0")
            .WaitAsync(TimeSpan.FromSeconds(5));
        return result.Succeeded && result.ResultAsJson == "true";
    }

    private static async Task<bool> HasVisiblePdfPageAsync(CoreWebView2 core)
    {
        using var buffer = new MemoryStream();
        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, buffer).WaitAsync(TimeSpan.FromSeconds(5));
        buffer.Position = 0;
        using var pixels = new Bitmap(buffer);
        int green = 0;
        for (int x = 0; x < pixels.Width; x += 8)
        for (int y = 0; y < pixels.Height; y += 8)
        {
            var color = pixels.GetPixel(x, y);
            if (color.G >= 140 && color.G > color.R + 80 && color.G > color.B + 80 && ++green >= 40) return true;
        }
        return false;
    }

    private static byte[] MakeVisiblePdf()
    {
        using var stream = new MemoryStream();
        void Write(string text) => stream.Write(Encoding.ASCII.GetBytes(text));
        const string paint = "0 0.65 0 rg\n0 0 360 290 re f\n";
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 360 290] /Resources << >> /Contents 4 0 R >>",
            $"<< /Length {paint.Length} >>\nstream\n{paint}endstream"
        ];
        Write("%PDF-1.4\n");
        var offsets = new List<long>();
        for (int i = 0; i < objects.Length; i++)
        {
            offsets.Add(stream.Position);
            Write($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        long xref = stream.Position;
        Write("xref\n0 5\n0000000000 65535 f \n");
        foreach (long offset in offsets) Write(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        Write($"trailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return stream.ToArray();
    }

    private async Task ScrollAndRespondAsync()
    {
        await WaitForCourse101();
        await Eval<bool>("""
            window.partialPaints = 0;
            const onReviewForWheel = handlers.review;
            handlers.review = data => {
                if (data.scanning && data.catalogMerge) window.partialPaints++;
                onReviewForWheel(data);
            };
            true;
            """);
        await Click("#organizeCourse");
        await _fixture.MetadataStarted.Task.WaitAsync(TimeSpan.FromSeconds(8));
        try
        {
            await WaitJs("state.review?.scanning && state.review.files.size >= 180", "long organizer list during scan");
            await ScrollWorkspaceAsync();
        }
        finally { _fixture.ReleaseMetadata.TrySetResult(); }
    }

    private async Task ScrollWorkspaceAsync()
    {
        await CdpAsync("Emulation.setFocusEmulationEnabled", new { enabled = true });
        Form.ClientSize = new Size((int)Math.Ceiling(1760 * Form.DeviceDpi / 96d), (int)Math.Ceiling(515 * Form.DeviceDpi / 96d));
        _browser.ZoomFactor = 2;
        await WaitJs("innerWidth > 760 && innerHeight < 320", "short desktop viewport");

        const string geometry = """
            (() => {
                const status = document.querySelector('.connection').getBoundingClientRect();
                return [document.getElementById('reviewScroll').scrollTop, window.scrollY, status.top, status.bottom, innerHeight];
            })()
            """;
        var initial = await Eval<double[]>(geometry);
        var point = await Eval<double[]>("""
            (() => {
                const bounds = document.getElementById('reviewScroll').getBoundingClientRect();
                return [bounds.left + bounds.width / 2, bounds.top + Math.min(20, bounds.height / 2)];
            })()
            """);
        // Chromium may continue applying wheel deltas after CDP acknowledges the input.
        // Measure forward motion before any reverse input can scroll a short pane back to zero.
        const string wheelSettled = "performance.now() - window.reviewWheelLastScroll >= 300";
        await Eval<bool>("""
            (() => {
                window.reviewWheelLastScroll = performance.now();
                for (const id of ['reviewList', 'reviewScroll']) document.getElementById(id).addEventListener('scroll',
                    () => { window.reviewWheelLastScroll = performance.now(); }, { passive: true });
                return true;
            })()
            """);
        for (int step = 0; step < 24; ++step)
            await CdpAsync("Input.dispatchMouseEvent", new { type = "mouseWheel", x = point[0], y = point[1], deltaX = 0, deltaY = 56 });
        await WaitJs($"$('reviewScroll').scrollTop > {initial[0].ToString(CultureInfo.InvariantCulture)}", "wheel advances in the outer review pane");
        await WaitJs(wheelSettled, "outer review wheel burst settles");
        var final = await Eval<double[]>(geometry);

        // Bring the list itself into view and let Chromium handle an actual burst of wheel input.
        await Eval<bool>("document.getElementById('reviewList').scrollIntoView({block:'start', behavior:'instant'}); true;");
        var listPoint = await Eval<double[]>("""
            (() => {
                const list = document.getElementById('reviewList').getBoundingClientRect();
                const scroll = document.getElementById('reviewScroll').getBoundingClientRect();
                return [list.left + list.width / 2, (Math.max(scroll.top, list.top) + Math.min(scroll.bottom, list.bottom)) / 2];
            })()
            """);
        // Keep the last metadata request on the fixture gate while measuring both scroll boxes.
        for (int step = 0; step < 70; ++step)
            await CdpAsync("Input.dispatchMouseEvent", new { type = "mouseWheel", x = listPoint[0], y = listPoint[1], deltaX = 0, deltaY = step < 55 ? 140 : -82 });
        await WaitJs("document.getElementById('reviewList').scrollTop > 0", "wheel advances inside the file list");
        await WaitJs(wheelSettled, "wheel burst settles before the drawer check");
        var afterList = await Eval<double[]>(geometry);
        var beforeDrawer = await Eval<double[]>("[document.getElementById('reviewList').scrollTop, document.getElementById('reviewScroll').scrollTop, window.scrollY]");
        await CdpAsync("Emulation.setEmulatedMedia", new { features = new[] { new { name = "prefers-reduced-motion", value = "no-preference" } } });
        await ArmDrawerMotionProbeAsync();
        await Click("#categoryDrawerToggle");
        await WaitJs("document.getElementById('categoryDrawer').dataset.open === 'true' && " +
            "getComputedStyle(document.getElementById('categoryDrawerPanel')).visibility === 'visible'", "drawer opens over a scrolled list");
        Check(await Eval<bool>("""
            (() => {
                const panel = document.getElementById('categoryDrawerPanel');
                const rect = panel.getBoundingClientRect();
                const folders = [...panel.querySelectorAll('.category-folder')];
                panel.scrollTop = 0;
                const first = folders[0]?.getBoundingClientRect();
                panel.scrollTop = panel.scrollHeight;
                const last = folders.at(-1)?.getBoundingClientRect();
                panel.scrollTop = 0;
                return rect.top >= 0 && rect.bottom <= document.getElementById('reviewFooter').getBoundingClientRect().top && rect.left >= 0 && rect.right <= innerWidth + 1 &&
                    !!first && first.top >= rect.top && first.bottom <= rect.bottom &&
                    !!last && last.top >= rect.top && last.bottom <= rect.bottom;
            })()
            """), "The drawer stays in the viewport and its first and last category remain reachable by scrolling the panel.");
        var frames = await ReadDrawerMotionProbeAsync();
        var during = frames.TakeWhile(frame => frame[1] < 1).Concat(frames.Where(frame => frame[1] == 1).Take(1)).ToArray();
        Check(during.Length > 1 && during.Any(frame => frame[1] > .01 && frame[1] < .99) && during[^1][1] == 1,
            "The real WebView2 animation presents intermediate opacity above a long list and reaches its endpoint.");
        double[] intervals = during.Zip(during.Skip(1), (a, b) => b[0] - a[0]).Order().ToArray();
        int rows = await Eval<int>("$('reviewList').children.length");
        Console.WriteLine($"Drawer motion (WebView2 {_browser.CoreWebView2.Environment.BrowserVersionString}) over {rows} rows: {during.Length} rAF samples in {during[^1][0]:F0} ms; " +
            $"frame interval median {intervals[intervals.Length / 2]:F1} ms, max {intervals[^1]:F1} ms.");
        var openedDrawer = await Eval<double[]>("[document.getElementById('reviewList').scrollTop, document.getElementById('reviewScroll').scrollTop, window.scrollY]");
        await Click("#categoryDrawerToggle");
        await WaitJs("document.getElementById('categoryDrawer').dataset.open === 'false'", "drawer closes");
        var closedDrawer = await Eval<double[]>("[document.getElementById('reviewList').scrollTop, document.getElementById('reviewScroll').scrollTop, window.scrollY]");
        Check(beforeDrawer.SequenceEqual(openedDrawer) && beforeDrawer.SequenceEqual(closedDrawer),
            $"Drawer scroll coordinates changed: before [{string.Join(",", beforeDrawer)}], open [{string.Join(",", openedDrawer)}], closed [{string.Join(",", closedDrawer)}].");
        Check(await Eval<bool>("""
            (() => {
                const list = $('reviewList'), before = list.scrollTop;
                renderReview();
                if (!(before > 0 && list.scrollTop === before)) return false;
                changeReviewFilter('Lecture');
                changeReviewFilter('all');
                return list.scrollTop === 0 && list.scrollHeight > list.clientHeight;
            })()
            """), "A refresh preserves scroll, but switching filters resets even a long list to the top.");
        await CdpAsync("Emulation.setEmulatedMedia", new { features = Array.Empty<object>() });
        _fixture.ReleaseMetadata.TrySetResult();
        await MouseAsync("mousePressed", "#navCourses");
        await MouseAsync("mouseReleased", "#navCourses");
        await WaitJs("state.view === 'courses' && document.getElementById('reviewView').hidden", "navigation responds after wheel input");
        await WaitForCourse101();
        var courseListPoint = await Eval<double[]>("""
            (() => {
                const list = document.querySelector('.course-detail-body');
                list.scrollIntoView({block:'start', behavior:'instant'});
                const bounds = list.getBoundingClientRect();
                return [bounds.left + bounds.width / 2, (Math.max(0, bounds.top) + Math.min(innerHeight, bounds.bottom)) / 2];
            })()
            """);
        for (int step = 0; step < 24; ++step)
            await CdpAsync("Input.dispatchMouseEvent", new { type = "mouseWheel", x = courseListPoint[0], y = courseListPoint[1], deltaX = 0, deltaY = 108 });
        await WaitJs("document.querySelector('.course-detail-body').scrollTop > 0", "wheel advances inside the course directory");
        var afterCourse = await Eval<double[]>(geometry);
        await WaitJs("state.review && !state.review.scanning && state.review.files.size >= 180", "completed scan retains every file");
        int partialPaints = await Eval<int>("window.partialPaints");
        Console.WriteLine($"Wheel: main {initial[0]:F0}->{final[0]:F0}, page {initial[1]:F0}->{final[1]:F0}, " +
            $"status bottom {initial[3]:F0}->{final[3]:F0}->{afterList[3]:F0}->{afterCourse[3]:F0}, viewport {final[4]:F0}; partial updates {partialPaints}");
        Check(initial[3] <= initial[4] && final[0] > initial[0] && final[1] == 0 &&
            Math.Abs(initial[2] - final[2]) < 1 && Math.Abs(initial[2] - afterList[2]) < 1 && Math.Abs(initial[2] - afterCourse[2]) < 1,
            "A visible login status must stay fixed; only the right content should scroll.");
        Check(partialPaints is > 0 and <= 12, "A fast scan must show incremental results without repainting the full list for each group.");
        Console.WriteLine("PASS visible login status stays fixed while wheel input advances a large list");
    }
}

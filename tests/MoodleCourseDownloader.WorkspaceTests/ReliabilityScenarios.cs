using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    private async Task CaptureLossAsync()
    {
        string handle = RowSelector(2, ".drag-handle");
        _browser.Focus();
        await MouseAsync("mouseMoved", handle);
        await MouseAsync("mousePressed", handle);
        try
        {
            await WaitJs("!!reviewDrag", "pressed handle before capture loss");
            double[] point = await Eval<double[]>("[reviewDrag.x, reviewDrag.y]");
            await MouseAtAsync("mouseMoved", point[0] + 1, point[1], held: true);
            Check(await Eval<bool>("""
                (() => {
                    const drag = reviewDrag;
                    drag.row.dispatchEvent(new PointerEvent('lostpointercapture', { bubbles: true, pointerId: drag.pointer }));
                    if (reviewDrag !== drag || drag.active) return false;
                    window.lossProbe = drag.capture.hasPointerCapture(drag.pointer) ? 'native release' : 'injected loss';
                    if (window.lossProbe === 'native release') drag.capture.releasePointerCapture(drag.pointer);
                    else drag.capture.dispatchEvent(new PointerEvent('lostpointercapture', {
                        bubbles: true, pointerId: drag.pointer, pointerType: 'mouse', buttons: 1 }));
                    return true;
                })()
                """), "Ignore loss from another element before releasing the actual mouse capture. " +
                await Eval<string>("JSON.stringify([window.testDragTrace,reviewDrag?.active,reviewDrag?.retried,reviewDrag?.capture.hasPointerCapture(reviewDrag.pointer)])"));
            await MouseAsync("mouseMoved", "#categoryDrawerToggle", true);
            Check(await Eval<bool>("reviewDrag?.retried === true && reviewDrag.active && $('categoryDrawer').dataset.open === 'true'"),
                "Capture loss before threshold must recover once. " + await Eval<string>("JSON.stringify(window.testDragTrace)"));
            await Eval<bool>("window.dispatchEvent(new Event('blur')); true;");
            Check(await Eval<bool>("!reviewDrag && !$('reviewView').dataset.dragging"), "Blur still cancels a recovered drag.");
        }
        finally { await MouseAsync("mouseReleased", handle); }
        await WaitJs("$('categoryDrawer').dataset.open === 'false' && $('dragPreview').hidden", "interrupted drag cleaned up");
        Console.WriteLine("PASS pre-threshold loss, one recovery and blur cancellation: " + await Eval<string>("window.lossProbe"));
    }

    private async Task ReceiptFailuresAsync()
    {
        await WaitJs("!state.picking && !pendingCategory && state.review?.undo?.entries.length === 2", "saved multi-row assignment");
        string library = Directory.GetFiles(AccountPath("library"), "library-*.dpapi").Single();
        byte[] before = File.ReadAllBytes(library);
        using (File.Open(library + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnMessage(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs args)
            {
                if (args.WebMessageAsJson.Contains("catalogOverrides", StringComparison.Ordinal)) delivered.TrySetResult();
            }
            _browser.CoreWebView2.WebMessageReceived += OnMessage;
            Check(await Eval<bool>("""
                (() => {
                    undoMove();
                    const pending = pendingCategory;
                    handlers.categoryReceipt({ requestId: pending.requestId - 1, saved: true, persistent: true });
                    return pending === pendingCategory && $('chooseLocation').disabled && $('undoMove').disabled && $('folderLab').disabled &&
                        getTextCopy($('undoMessage')).key === 'catalog.saving' && $('categoryDropFeedback').hidden;
                })()
                """), "A pending undo blocks confirmation and ignores a stale success receipt.");
            await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            _browser.CoreWebView2.WebMessageReceived -= OnMessage;
            Check(await Eval<bool>("!!pendingCategory"), "Window must process a WebView round trip while the writer is waiting on the lock.");
            Console.WriteLine("PASS UI remains responsive during shared library lock contention");
            await WaitJs("!pendingCategory && getTextCopy($('toast'))?.key === 'catalog.overrideSaveFailed'", "locked library rejects undo");
            Check(await Eval<bool>("state.review.undo?.entries.length === 2 && state.review.files.get(2).category === 'Lab' && " +
                "state.review.files.get(2).manual && !$('check-2').checked && !$('undoMove').disabled"), "Failed undo restores the original selection and undo action.");
            await Eval<bool>("moveReviewFiles([2], 'Tutorial'); true;");
            await WaitJs("!pendingCategory && state.review.files.get(2).category === 'Lab' && $('categoryDropFeedback').hidden", "failed move rolls back");
        }
        await Eval<bool>("""
            (() => {
                const original = handlers.categoryReceipt;
                handlers.categoryReceipt = data => {
                    window.rejectedBatch = data.requestId === 1234567 && !data.saved;
                    handlers.categoryReceipt = original;
                    original(data);
                };
                send('catalogOverrides', { requestId: 1234567, reviewId: state.review.id, revision: state.review.revision,
                    changes: [{key: state.review.files.get(2).key, category:'Tutorial'}, {key:'invalid',category:'Lab'}] });
                return true;
            })()
            """);
        await WaitJs("window.rejectedBatch", "invalid batch rejected as a whole");
        Check(before.SequenceEqual(File.ReadAllBytes(library)), "Failed changes cannot alter the stored library.");
        int chars = await Eval<int>("""
            JSON.stringify({action:'chooseLocation', requestId: 123, expires:Date.now(), reviewId:42, revision:99,
                selection:Array.from({length:40000},(_, i)=>transferChoice({id:i+1, category:'Assignment', manual:true},false))}).length
            """);
        Check(chars < 4000000, "A 40,000-item manual Assignment batch should fit the bridge limit.");
        Console.WriteLine($"PASS 40000 manual Assignment choices: {chars} JSON characters");
        Check(await Eval<bool>("""
            (() => {
                requestPicker('chooseLocation', { reviewId: state.review.id, selection: 'x'.repeat(4000001) });
                return !state.picking && !pendingPicker && !$('chooseLocation').disabled &&
                    getTextCopy($('toast')).key === 'common.messageTooLarge';
            })()
            """), "Oversized selection releases the picker immediately.");
        await Eval<bool>("toast(''); bridge.postMessage({ action: 'chooseLocation', selection: 'x'.repeat(4000001) }); true;");
        await WaitJs("getTextCopy($('toast'))?.key === 'common.messageTooLarge' && !state.picking", "host size limit has visible feedback");
        Check(await Eval<bool>("""
            (() => {
                toast('');
                requestPicker('libraryPickPath', { reviewId: state.review.id, course: 101, expires: 1 });
                handlers.pickerClosed({requestId: pendingPicker.requestId-1});
                return state.picking;
            })()
            """), "A stale picker close cannot unlock a newer request.");
        await WaitJs("!state.picking && !pendingPicker && getTextCopy($('toast'))?.key === 'common.operationFailed'", "expired picker rejected before dialog");
        Check(_picks == 0 && _fixture.Transfers.IsEmpty, "No picker or transfer on rejected submissions.");
        Console.WriteLine("PASS real shared-writer contention, stale receipt, rejected move and undo, oversized bridge messages");
    }

    internal async Task StartupFailureScenariosAsync()
    {
        foreach (bool missing in new[] { true, false })
        {
            string root = Directory.CreateDirectory(AccountPath("startup-" + missing)).FullName;
            foreach (string file in WorkspaceProtocol.Resources.Where(name => name != "workspace.js"))
                File.Copy(Path.Combine(AppContext.BaseDirectory, "Workspace", file), Path.Combine(root, file));
            if (!missing) File.WriteAllText(Path.Combine(root, "workspace.js"), "window.chrome.webview.postMessage({action:'ready'});");
            var fixture = new MoodleFixture();
            var ui = new WorkspaceScenarios(root, null, fixture, new AccountStore(Path.Combine(root, "accounts.dpapi")),
                "profile", CatalogTestTiming with { Background = false }, workspaceDirectory: root, startupTimeoutMs: 4000);
            using var window = ui.Form;
            window.ShowInTaskbar = false;
            window.Show();
            try
            {
                await WaitUntil(() => window.Controls.OfType<FlowLayoutPanel>().Any(), "native startup failure panel");
                Check(!ui._browser.Visible && window.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Label>().Any(l => l.Visible && l.Text.Length > 0),
                    "No hidden or blank startup fallback.");
                if (!missing)
                {
                    Check(ui._browser.CoreWebView2?.Source == "https://moodle-workspace.example/index.html", "The test page reached navigation.");
                    await ui.Eval<bool>("window.chrome.webview.postMessage({action:'rendered'}); true;");
                    await Task.Delay(150);
                    Check(!ui._browser.Visible && fixture.Directories.IsEmpty, "Late ready cannot reopen a failed workspace.");
                }
            }
            finally { window.Close(); }
        }
        Console.WriteLine("PASS missing startup script and missing rendered acknowledgement both show a native fallback");
    }
}

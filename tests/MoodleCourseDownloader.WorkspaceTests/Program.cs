using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string? capture = args is ["--capture" or "--review-drag", var path] ? Path.GetFullPath(path) : null;
        bool performance = args is ["--performance"];
        bool visual = args is ["--visual"];
        bool reviewDragOnly = args is ["--review-drag"] or ["--review-drag", _];
        bool previewAndScrollOnly = args is ["--preview-scroll"];
        bool zipAndActivityOnly = args is ["--zip-activity"];
        bool downloadPolishOnly = args is ["--download-polish"];
        bool languageOnly = args is ["--language"];
        bool uiCopyOnly = args is ["--ui-copy"] or ["--ui-copy", _];
        bool agentSetupOnly = args is ["--agent-setup"];
        bool registeredAgentPresenceOnly = args is ["--registered-agent-presence", _, _];
        bool firstRunOnly = args is ["--first-run"] or ["--first-run", _];
        bool diagnosticOnly = args is ["--diagnostic-logs"];
        bool deepOrganizeOnly = args is ["--deep-organize"] or ["--deep-organize", _];
        bool organizerNavigationOnly = args is ["--organizer-navigation"] or ["--organizer-navigation", _];
        if (args.Length != 0 && !performance && !visual && capture is null && !reviewDragOnly && !previewAndScrollOnly && !zipAndActivityOnly && !downloadPolishOnly && !organizerNavigationOnly && !languageOnly && !uiCopyOnly && !agentSetupOnly && !registeredAgentPresenceOnly && !firstRunOnly && !deepOrganizeOnly && !diagnosticOnly)
        {
            Console.Error.WriteLine("Usage: MoodleCourseDownloader.WorkspaceTests [--performance | --visual | --capture PATH | --review-drag [PNG_PATH] | --preview-scroll | --zip-activity | --download-polish | --language | --ui-copy [CAPTURE_DIRECTORY] | --agent-setup | --registered-agent-presence AGENT_EXE CLIENT_NAME | --first-run [CAPTURE_DIRECTORY] | --diagnostic-logs | --deep-organize [LEGACY_CORE_DLL] | --organizer-navigation [LEGACY_CORE_DLL]]");
            return 2;
        }

        // The existing localized copy assertions are independent of the host machine language.
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        string root = Directory.CreateTempSubdirectory("moodle-workspace-tests-").FullName;
        var test = new WorkspaceScenarios(root, capture);
        int exit = 1;
        using (var form = test.Form)
        {
            form.ShowInTaskbar = false;
            form.Shown += async (_, _) =>
            {
                try
                {
                    if (visual) await test.CaptureWorkspaceAsync();
                    else if (performance) await test.MeasureReviewAsync();
                    else if (reviewDragOnly) await test.RunReviewDragScenariosAsync();
                    else if (deepOrganizeOnly) await test.RunDeepOrganizeScenariosAsync(args.Length == 2 ? args[1] : null);
                    else if (languageOnly) await test.RunLanguageScenariosAsync();
                    else if (uiCopyOnly) await test.RunUiCopyScenariosAsync(args.Length == 2 ? Path.GetFullPath(args[1]) : null);
                    else if (agentSetupOnly) await test.RunAgentSetupScenariosAsync();
                    else if (registeredAgentPresenceOnly) await test.VerifyRegisteredAgentPresenceAsync(args[1], args[2]);
                    else if (firstRunOnly) await test.RunFirstRunScenariosAsync(args.Length == 2 ? Path.GetFullPath(args[1]) : null);
                    else if (diagnosticOnly) await test.RunDiagnosticScenariosAsync();
                    else if (organizerNavigationOnly) await test.RunOrganizerNavigationScenariosAsync(args.Length == 2 ? args[1] : null);
                    else
                    {
                        if (!previewAndScrollOnly && !zipAndActivityOnly && !downloadPolishOnly)
                        {
                            await test.RunAgentSetupScenariosAsync();
                            await test.RunFirstRunScenariosAsync();
                            await test.RunLanguageScenariosAsync();
                            await test.RunUiCopyScenariosAsync(null);
                            await test.RunAsync();
                            await test.StartupFailureScenariosAsync();
                            await test.RunCatalogScenariosAsync();
                            await test.RunLibraryScenariosAsync();
                            await test.RunDiagnosticScenariosAsync();
                            await test.RunReviewPreviewScenariosAsync();
                            await test.RunMatchingAndLayoutScenariosAsync();
                            await test.RunOrganizerNavigationScenariosAsync();
                        }
                        if (!previewAndScrollOnly && !downloadPolishOnly) await test.RunZipAndActivityScenariosAsync();
                        if (!zipAndActivityOnly && !downloadPolishOnly) await test.RunPreviewAndScrollScenariosAsync();
                        if (!previewAndScrollOnly && !zipAndActivityOnly) await test.RunDownloadPolishScenariosAsync();
                        if (!previewAndScrollOnly && !zipAndActivityOnly && !downloadPolishOnly) await test.RunDeepOrganizeScenariosAsync();
                    }
                    exit = 0;
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine(error);
                }
                finally { form.Close(); }
            };
            Application.Run(form);
        }

        // The browser subprocess can retain the temporary profile briefly after closing the form.
        var resolved = Path.GetFullPath(root);
        if (!string.Equals(Path.GetDirectoryName(resolved), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(resolved).StartsWith("moodle-workspace-tests-", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected test directory.");
        for (int attempt = 0; ; ++attempt)
        {
            try { Directory.Delete(resolved, recursive: true); break; }
            catch (IOException) when (attempt < 100) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) when (attempt < 100) { Thread.Sleep(100); }
        }
        return exit;
    }
}

internal sealed partial class WorkspaceScenarios
{
    private readonly string _root;
    private readonly string? _capture;
    private readonly MoodleFixture _fixture;
    private readonly AccountStore _accountStore;
    private readonly WebView2 _browser;
    private string? _destination;
    private int _picks;
    private bool _archivePick;

    internal WorkspaceScenarios(string root, string? capture)
        : this(root, capture, new(), new(Path.Combine(root, "accounts.dpapi")), "profile",
            WorkspaceCatalogTiming.Default with { Background = false })
    {
        _accountStore.Add("fixture-first", "fixture-first-pass");
    }

    private WorkspaceScenarios(string root, string? capture, MoodleFixture fixture, AccountStore store,
        string profile, WorkspaceCatalogTiming timing, Func<string, bool, string?>? pick = null,
        Func<CoursePreviewKind, string?>? pickPreviewApplication = null, ExternalCoursePreview? externalCoursePreview = null,
        Func<int, bool>? confirmZipRead = null, Func<string, string?>? pickZipArchive = null,
        DeepOrganizeRegistry? deepRegistry = null, TimeProvider? deepClock = null, Func<string?>? deepResultPicker = null,
        Action<string>? deepClipboard = null, Action? deepBeforeReceipt = null,
        Func<System.Net.CookieContainer, HttpMessageHandler>? moodleOpen = null,
        DiagnosticLog? diagnosticLog = null, Func<string?>? pickLogArchive = null,
        AgentSetup? agentSetup = null, Action<string>? agentClipboard = null, FirstRunStore? firstRunStore = null,
        FirstRunProgress? firstRun = null, Func<WorkspaceManualLogin?>? manualLogin = null, bool useRegisteredAgent = false,
        string? workspaceDirectory = null, int startupTimeoutMs = 30000, Func<int, int, bool>? confirmDeepRead = null)
    {
        _root = root;
        _capture = capture;
        _fixture = fixture;
        _accountStore = store;
        Form = new(new MoodleClient(moodleOpen ?? _fixture.Open), _accountStore, new(AccountPath("legacy.dpapi")), new(AccountPath("preferences.json")),
            () => new DateOnly(2026, 12, 7), pick ?? PickDestination, AccountPath(profile), new(AccountPath("catalog")), timing,
            new(AccountPath("library")), confirmZipRead: confirmZipRead, pickZipArchive: pickZipArchive,
            pickPreviewApplication: pickPreviewApplication, externalCoursePreview: externalCoursePreview,
            deepRegistry: deepRegistry ?? new(AccountPath("deep-organize")), deepClock: deepClock, deepResultPicker: deepResultPicker,
            deepClipboard: deepClipboard, deepBeforeReceipt: deepBeforeReceipt, diagnosticLog: diagnosticLog, pickLogArchive: pickLogArchive,
            agentSetup: useRegisteredAgent ? null : agentSetup ?? new AgentSetup(AppContext.BaseDirectory),
            agentClipboard: agentClipboard, firstRunStore: firstRunStore,
            firstRun: firstRun, manualLogin: manualLogin, workspaceDirectory: workspaceDirectory, startupTimeoutMs: startupTimeoutMs,
            confirmDeepRead: confirmDeepRead ?? ((_, _) => throw new InvalidOperationException("Unexpected content download confirmation.")));
        _browser = Form.Controls.OfType<WebView2>().Single();
    }

    internal WorkspaceForm Form { get; }

    internal async Task RunAsync()
    {
        await StartupAndFiltersAsync();
        await CheckWorkspaceProtocolAsync();
        await CheckCourseSearchAsync();
        await OrganizeAndCancelLocationAsync();
        await DragOrganizerAsync();
        await DownloadSelectedAsync();
        await RetryScanAsync();
        await RefreshAndPauseScanAsync();
        await ArchiveSemesterAsync();
        await CachedReselectionAsync();
        await RenewSessionAndRetryAsync();
        await CancelAndRetryAsync();
        await PreviewAsync();
        await AccountsAsync();
        Console.WriteLine("12/12 workspace WebView2 scenarios passed.");
    }

    private async Task CheckWorkspaceProtocolAsync()
    {
        static bool Accepted(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return WorkspaceProtocol.Accepts(doc.RootElement.GetProperty("action").GetString(), doc.RootElement);
        }
        Check(Accepted("""{"action":"ready"}""") && Accepted("""{"action":"review","version":1,"organizerRequestId":1}""") &&
            !Accepted("""{"action":"unknown"}""") && !Accepted("""{"action":"refresh","version":2}""") &&
            !Accepted("""{"action":"saveLanguage","requestId":-1}""") && !Accepted("""{"action":"review"}""") &&
            !Accepted("""{"action":"workspaceView","view":"nonexistent"}"""), "Host rejects invalid workspace actions and identifiers.");
        Check(await Eval<bool>($"contract?.actions.size === {WorkspaceProtocol.Actions.Length} && contract.maxChars === {WorkspaceProtocol.MaxChars} && Object.keys(handlers).length === {WorkspaceProtocol.Events.Length}"),
            "Live handshake matches the native contract.");
        Check(await Eval<bool>("""
            (() => {
                toast('');
                receiveMessage({data:{version:2,type:'toast',data:{message:'wrong version'}}});
                receiveMessage({data:{version:1,type:'unknown',data:{}}});
                if (!$('toast').hidden) return false;
                receiveMessage({data:{version:1,type:'comparison',data:{message:'compatibility'}}});
                const ok = $('toast').textContent === 'compatibility';
                toast('');
                return ok;
            })()
            """), "Only known versioned events reach the page.");
        Console.WriteLine("PASS workspace protocol handshake, identifier validation, unknown events and comparison compatibility");
    }

    internal async Task RunReviewDragScenariosAsync()
    {
        await StartupAndFiltersAsync();
        await OrganizeAndCancelLocationAsync();
        await DragOrganizerAsync();
    }

    private async Task CachedReselectionAsync()
    {
        await Click("#navCourses");
        await WaitForCourse101();
        _fixture.Directories.Clear();
        _fixture.Metadata.Clear();
        await Click(".course-entry[data-course='102']");
        await WaitJs("!!document.querySelector('[data-activity=\"21\"]')", "second course is loaded");
        bool showedLoading = await Eval<bool>("(document.querySelector(\".course-entry[data-course='101']\").click(), state.directory?.loading === true)");
        await WaitForCourse101();
        Console.WriteLine($"PASS warm A→B→A: directory={_fixture.Directories.Count}, metadata={_fixture.Metadata.Count}, loading={showedLoading}");
        Check(_fixture.Directories.IsEmpty && _fixture.Metadata.IsEmpty && !showedLoading, "A warm course must render immediately, with zero directory/metadata requests.");
    }

    private async Task StartupAndFiltersAsync()
    {
        await WaitUntil(() => _browser.CoreWebView2?.Source == "https://moodle-workspace.example/index.html", "local WebView2 navigation");
        await WaitJs("document.querySelector('.course-entry[data-course=\"101\"]')?.getAttribute('aria-current') === 'true' && !!document.getElementById('organizeCourse') && !document.getElementById('organizeCourse').disabled && !!document.querySelector('[data-activity=\"13\"]')",
            "startup session and first course");
        Check(_browser.CoreWebView2.Profile.IsInPrivateModeEnabled, "The local workspace must be InPrivate.");
        Check(_fixture.Logins.SequenceEqual(["fixture-first"]), "Startup submits the saved account once.");
        Check(_accountStore.ReadDefaultSession(_accountStore.Load().DefaultAccount!).Count == 1, "The refreshed cookie was saved in the encrypted account store.");
        Check(await Eval<string>("document.getElementById('termFilter').value") == "2026/09", "Startup selects the current term.");
        Check(await Eval<int>("document.querySelectorAll('.course-entry').length") == 2, "Only current-term courses are initially shown.");

        await Change("#yearFilter", "2025");
        await WaitJs("document.querySelectorAll('.course-entry').length === 1 && !!document.querySelector('.course-entry[data-course=\"103\"]')", "past academic year");
        await Change("#yearFilter", "");
        await Change("#termFilter", "other");
        await WaitJs("document.querySelectorAll('.course-entry').length === 1 && !!document.querySelector('.course-entry[data-course=\"104\"]')", "uncategorized courses");
        await Change("#yearFilter", "2026");
        await Change("#termFilter", "2026/09");
        await WaitForCourse101();
        Console.WriteLine("PASS saved default startup, isolated WebView and academic-year/semester filters");
    }

    private async Task OrganizeAndCancelLocationAsync()
    {
        _fixture.Directories.Clear();
        _fixture.Metadata.Clear();
        await Click("#organizeCourse");
        await WaitForReview(4);
        Check(_fixture.Directories.IsEmpty && _fixture.Metadata.Order().SequenceEqual([11, 12, 13]),
            "Opening an already displayed course only reads its three missing metadata entries.");
        Check(_picks == 0 && _fixture.Transfers.IsEmpty, "The course-level organizer opens before any location picker or transfer.");
        await ReusedReviewRowsAsync();
        await CheckReviewSearchAsync();
        Check(await RowText(MoodleFixture.LongFileName, ".category-cell") is "Others待确认", "Ambiguous material is marked for review.");
        Check((await RowText("Lab 7.pdf", ".file-context")).Contains("实践资料", StringComparison.Ordinal), "Folder provenance is shown.");
        Check(await Eval<bool>("!document.querySelector('#reviewList .evidence, #reviewTableHeading [data-i18n=\"review.evidence\"]') && " +
            "[...state.review.files.values()].some(file => file.fileName === 'Lab 7.pdf' && file.evidence)"),
            "Classification evidence is retained in the data but no longer shown as a column.");

        await Change("#reviewFilter", "pending");
        Check(await Eval<int>("document.querySelectorAll('.review-row').length") >= 1, "Pending filter shows ambiguous files.");
        await Change("#reviewFilter", "all");
        await Click(RowSelector(2, ".check-target input"));
        await SelectMoveRows();
        Check(await Eval<int>("document.querySelectorAll('.review-row[data-picked=true]').length") == 2, "Two separate rows can be picked without modifiers.");
        Check(await Eval<int>("document.querySelectorAll('.review-row input:checked').length") == 3, "Moving is independent of the download checkboxes.");

        Form.ClientSize = new Size(700, 510);
        await WaitJs("window.innerWidth <= 760", "compact workspace viewport");
        Check(await Eval<bool>("document.documentElement.scrollWidth <= window.innerWidth && document.getElementById('folderLab').getBoundingClientRect().right < window.innerWidth && document.getElementById('chooseLocation').getBoundingClientRect().right < window.innerWidth"),
            "Long filenames, category folders and download control fit within the compact viewport.");

        await ClickCategoryAsync("#folderLab");
        Check(await RowText(MoodleFixture.LongFileName, ".category-cell") == "Lab" && await RowText("Lecture 2.pdf", ".category-cell") == "Lab" &&
            await Eval<bool>($"[...state.review.files.values()].filter(file => file.manual && file.category === 'Lab' && " +
                $"[\"Lecture 2.pdf\", {Js(MoodleFixture.LongFileName)}].includes(file.fileName)).length === 2"),
            "Both picked rows move to Lab and remain marked as manually classified.");
        Check(await Eval<string>("document.querySelector('#folderLab .folder-count').textContent") == "3", "Destination count updates immediately.");
        await Click("#undoMove");
        Check(await RowText("Lecture 2.pdf", ".category-cell") == "Lecture" && await RowText(MoodleFixture.LongFileName, ".category-cell") == "Others待确认",
            "Undo restores both categories and pending status.");

        await SelectMoveRows();
        await ClickCategoryAsync("#folderLab");
        await WaitJs("!pendingCategory && !!state.review.undo", "committed Lab classification before confirmation");
        await ReceiptFailuresAsync();
        await Click("#chooseLocation");
        await WaitUntil(() => _picks == 1, "cancelled folder selection");
        await WaitForReview(4);
        Check(!_archivePick && _fixture.Transfers.IsEmpty && await Eval<bool>("!document.querySelector('#check-2').checked"), "Cancellation retains the review and its download selection without any transfer.");
        Check(await RowText(MoodleFixture.LongFileName, ".category-cell") == "Lab", "Cancellation retains manual classification.");
        // ClientSize is in device pixels; WebView's CSS viewport is not on high-DPI displays.
        Form.ClientSize = new Size((int)Math.Ceiling(1240 * Form.DeviceDpi / 96.0),
            (int)Math.Ceiling(800 * Form.DeviceDpi / 96.0));
        Console.WriteLine("PASS visible organizer, provenance, multiple row picks, independent checks, undo, compact layout and cancelled picker");
    }

    private async Task DragOrganizerAsync()
    {
        const string tutorial = "#folderTutorial";
        const string assignment = "#folderAssignment";
        await WaitJs("window.innerWidth >= 900", "full workspace viewport before pointer input");
        await WaitJs("!state.picking", "previous folder picker closed");
        await Eval<bool>("""
            (() => {
                window.testDragTrace = [];
                const trace = t => { if (window.testDragTrace.length >= 20) window.testDragTrace.shift(); window.testDragTrace.push(t); };
                window.addEventListener('error', e => trace(['error', e.message, e.lineno]));
                for (const name of ['pointerdown', 'pointermove', 'pointerup', 'pointercancel', 'gotpointercapture', 'lostpointercapture', 'blur', 'click'])
                    window.addEventListener(name, e => trace([name, e.timeStamp, e.pointerId, e.target?.id || e.target?.nodeName,
                        e.relatedTarget?.id, document.hasFocus(), e.clientX, e.clientY, e.buttons, reviewDrag?.row?.isConnected,
                        reviewDrag?.active, e.pointerId && $('reviewList').hasPointerCapture(e.pointerId), $('categoryDrawer').dataset.open]), true);
                return true;
            })()
            """);
        await CdpAsync("Emulation.setEmulatedMedia", new { features = new[] { new { name = "prefers-reduced-motion", value = "no-preference" } } });
        if (await Eval<bool>("document.getElementById('categoryDrawer').dataset.open === 'true'"))
            await Click("#categoryDrawerToggle");
        Check(await Eval<int>("document.querySelectorAll('.drag-handle').length") == 4, "Each review row has its own drag handle.");
        await Change("#reviewFilter", "Lab");
        await CaptureLossAsync();
        // Pick a different row: dragging the unpicked second row must not move the first one.
        await Click(RowSelector(1, ".file-button"));
        await StartDragAsync(2, tutorial);
        await WaitJs("document.querySelector('#folderTutorial').dataset.dragOver === 'true' && document.querySelector('#dragPreview').textContent.includes('1 份')",
            "real mouse drag over Tutorial with exactly one file");
        Check(await Eval<bool>("""
            (() => {
                const ghost = $('dragPreview'), source = reviewDrag.row, origin = reviewDrag.origin;
                const row = ghost.querySelector('.drag-row'), rect = ghost.getBoundingClientRect();
                const grip = row?.querySelector('.drag-handle').getBoundingClientRect();
                const target = $('folderTutorial').getBoundingClientRect();
                const x = target.left + target.width / 2, y = target.top + target.height / 2;
                const slot = source.getBoundingClientRect();
                return !!row && ghost.inert && !row.querySelector('[id]') &&
                    row.querySelector('.file-name').textContent === source.querySelector('.file-name').textContent &&
                    Math.abs(rect.width - origin.width) < 1 && Math.abs(slot.top - origin.top) < 1 &&
                    Math.abs(slot.height - origin.height) < 1 && getComputedStyle(source.firstElementChild).opacity === '0' &&
                    x >= grip.left - 1 && x <= grip.right + 1 && y >= grip.top - 1 && y <= grip.bottom + 1 &&
                    $('folderTutorial').contains(document.elementFromPoint(x, y));
            })()
            """), "An inert whole row follows its grip, preserves the original slot and leaves the actual target hittable.");
        string redraw = await Eval<string>("""
            (() => {
                const drag = reviewDrag, row = drag.row;
                const capturedBefore = drag.capture.hasPointerCapture(drag.pointer);
                renderReview();
                return JSON.stringify({ same: reviewDrag === drag, list: drag.capture === $('reviewList'), capturedBefore,
                    capturedAfter: drag.capture.hasPointerCapture(drag.pointer), connected: row.isConnected,
                    source: row.dataset.dragSource === 'true', redraw: drag.redraw === true, trace: window.testDragTrace });
            })()
            """);
        using (var result = JsonDocument.Parse(redraw))
            Check(new[] { "same", "list", "connected", "source", "redraw" }.All(field => result.RootElement.GetProperty(field).GetBoolean()) &&
                result.RootElement.GetProperty("capturedBefore").GetBoolean() == result.RootElement.GetProperty("capturedAfter").GetBoolean(),
                "A queued review redraw cannot evict the source or make it lose pointer capture. " + redraw);
        if (_capture is not null)
        {
            double[] grip = await Eval<double[]>("[reviewDrag.x + 24, reviewDrag.y - 53]");
            await MouseAtAsync("mouseMoved", grip[0], grip[1], held: true);
            await WaitJs("!reviewDrag.category && !$('dragPreview').hidden && getComputedStyle($('categoryDrawerPanel')).opacity === '1'", "whole-row preview before the target");
            await using var screenshot = new FileStream(_capture, FileMode.CreateNew, FileAccess.Write);
            await _browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, screenshot);
            await MouseAsync("mouseMoved", tutorial, true);
        }
        await MouseAsync("mouseReleased", tutorial);
        await WaitJs("!pendingCategory && !!state.review.undo", "single drop acknowledged");
        Check(await Eval<bool>("!document.querySelector('#file-2') && document.querySelector('#file-1').getAttribute('aria-pressed') === 'true' && document.querySelector('#undoMessage').textContent.includes('1 份归入 Tutorial')"),
            "A single drop leaves the other picked row alone and is visible even after the moved row leaves its filter.");
        Check(await Eval<bool>("document.getElementById('categoryDrawer').dataset.open === String(window.testDrawerWasOpen)"),
            "A successful drop restores the drawer's prior open state.");
        Check(await Eval<string>("document.querySelector('#folderTutorial .folder-count').textContent") == "1", "Drag updates the destination count immediately.");
        await Click("#undoMove");
        Check(await RowText("Lecture 2.pdf", ".category-cell") == "Lab" && !await Eval<bool>("document.querySelector('#check-2').checked"),
            "Undo restores the filtered row without changing its download checkbox.");

        await ArmDragRowMotionProbeAsync();
        await StartDragAsync(1, tutorial);
        await MouseAsync("mouseReleased", tutorial);
        await WaitJs("window.testDragRowMotion.some(sample => sample.id === 'ghost' && sample.frames.length) && " +
            "window.testDragRowMotion.some(sample => sample.id === '2' && sample.frames.length) && $('dragPreview').hidden", "drop and filtered rows settle");
        string dropFrames = await Eval<string>("JSON.stringify(window.testDragRowMotion)");
        Check(await Eval<bool>("""
            window.testDragRowMotion.some(sample => sample.id === 'ghost' && sample.frames.some(([progress, , width, opacity]) =>
                progress > .03 && progress < .96 && width < sample.width - 1 && opacity > 0 && opacity < 1)) &&
            window.testDragRowMotion.some(sample => sample.id === '2' && sample.frames.some(([progress, top]) =>
                progress > .03 && progress < .96 && Math.abs(top - sample.top) > 1)) &&
            !document.querySelector('#reviewList [data-file="1"]') && !!document.querySelector('#reviewList [data-file="2"]')
            """), "Dropped card shrinks and fades into the category while the remaining row has genuine intermediate reflow frames. " + dropFrames);
        Console.WriteLine("PASS whole-row tracking, target landing and filtered row reflow [progress, top, width, opacity]: " + await Eval<string>("""
            JSON.stringify(window.testDragRowMotion.map(({ id, top, width, frames }) => ({ id, top, width,
                frameCount: frames.length, sample: frames.find(frame => frame[0] > .4 && frame[0] < .95) || frames.at(-1) })))
            """));
        await Click("#undoMove");

        await Change("#reviewFilter", "all");
        await SelectMoveRows();
        await StartDragAsync(1, assignment);
        Check(await Eval<bool>("$('dragPreview').textContent.includes('2 份') && $('dragPreview').dataset.group === 'true'"),
            "Dragging one picked row shows a stacked group and its count.");
        await Eval<bool>("window.testDragRowMotion.length = 0; true;");
        await KeyAsync("Escape", 27);
        await WaitJs("document.querySelector('#dragPreview').hidden && document.getElementById('categoryDrawer').dataset.open === String(window.testDrawerWasOpen)",
            "Escape cancels and restores the drawer");
        await MouseAsync("mouseReleased", assignment);
        Check(await Eval<bool>("document.querySelector('#dragPreview').hidden && document.querySelector('#undoStrip').hidden && document.querySelectorAll('[data-picked=true]').length === 2"),
            "Escape cancels and releasing afterwards does not move or deselect anything. " + await Eval<string>("JSON.stringify({picked:[...state.review.picked],undo:$('undoStrip').hidden,trace:window.testDragTrace.slice(-6)})"));
        Check(await Eval<bool>("""
            window.testDragRowMotion.some(sample => sample.id === 'ghost' && sample.frames.some(([progress, top, width]) =>
                progress > .03 && progress < .96 && Math.abs(top - sample.top) > 1 && Math.abs(width - sample.width) < 1)) &&
            !document.querySelector('[data-drag-source=true]')
            """), "Escape slides the full-size card back, then removes its placeholder.");
        await StartDragAsync(1, "#reviewHeading");
        await MouseAsync("mouseReleased", "#reviewHeading");
        Check(await RowText("Lecture 2.pdf", ".category-cell") == "Lab" &&
            await Eval<bool>("document.getElementById('categoryDrawer').dataset.open === String(window.testDrawerWasOpen)"),
            "Dropping outside a category changes nothing and restores the drawer.");

        await Eval<bool>("""
            (() => {
                window.testFeedbackAnimations = [];
                const animate = Element.prototype.animate;
                Element.prototype.animate = function(keyframes, options) {
                    if (this.id === 'categoryDropFeedback') window.testFeedbackAnimations.push(options.easing);
                    return animate.call(this, keyframes, options);
                };
                return true;
            })()
            """);
        await CdpAsync("Emulation.setEmulatedMedia", new { features = new[] { new { name = "prefers-reduced-motion", value = "no-preference" } } });
        await WaitJs("getComputedStyle(document.querySelector('.category-drawer-backing')).opacity === '0' && $('categoryDrawerPanel').inert",
            "closed drawer finished its transition and its targets cannot receive focus");
        await ArmDrawerMotionProbeAsync(assignment);
        await StartDragAsync(1, assignment);
        double[][] frames = await ReadDrawerMotionProbeAsync();
        Check(frames.Any(frame => frame[1] > .01 && frame[1] < .99 && frame[2] == 1) && frames[^1][1] == 1 &&
            await Eval<bool>("$('folderAssignment').dataset.dragOver === 'true'"),
            "Normal-duration drawer content fades through visible frames while real drop targets already accept input. " +
            $"Sampled [ms, opacity, hit]: {JsonSerializer.Serialize(frames)}");
        await MouseAsync("mouseReleased", assignment);
        await WaitJs("!pendingCategory && !!state.review.undo", "group drop acknowledged");
        Check(await RowText(MoodleFixture.LongFileName, ".category-cell") == "Assignment" &&
            await RowText("Lecture 2.pdf", ".category-cell") == "Assignment" &&
            await Eval<bool>("""
                (() => {
                    const feedback = $('categoryDropFeedback');
                    const rect = feedback.getBoundingClientRect();
                    return $('categoryDrawer').dataset.open === 'false' && $('categoryDrawerPanel').inert &&
                        !feedback.hidden && rect.width > 0 && rect.top >= 0 && rect.bottom <= innerHeight &&
                        feedback.textContent.includes('2 份已归入 Assignment') && getComputedStyle(feedback).pointerEvents === 'none' &&
                        window.testFeedbackAnimations.some(easing => easing.includes('cubic-bezier'));
                })()
                """), "The group moves once and the non-interactive success feedback animates outside the closed panel.");
        await Click("#undoMove");
        Check(await Eval<bool>("$('categoryDropFeedback').hidden"), "Undo clears the success feedback.");

        await CdpAsync("Emulation.setEmulatedMedia", new { features = new[] { new { name = "prefers-reduced-motion", value = "reduce" } } });
        Check(await Eval<bool>("getComputedStyle(document.querySelector('.category-drawer-backing')).transitionDuration.split(',').every(t=>parseFloat(t)===0)"),
            "Reduced motion also disables the backing transition.");
        await SelectMoveRows();
        await StartDragAsync(1, assignment);
        Check(await Eval<bool>("getComputedStyle($('categoryDrawerPanel')).opacity === '1' && $('categoryDrawerPanel').getAnimations().length === 0 && " +
                "getComputedStyle($('dragPreview')).display === 'none' && getComputedStyle(reviewDrag.row.firstElementChild).opacity === '1'"),
            "Reduced motion opens the target panel immediately.");
        await MouseAsync("mouseReleased", assignment);
        await WaitJs("!pendingCategory && !!state.review.undo", "reduced-motion drop acknowledged");
        Check(await RowText(MoodleFixture.LongFileName, ".category-cell") == "Assignment" && await Eval<bool>(
                "!$('categoryDropFeedback').hidden && !$('categoryDropFeedback').getAnimations().length && window.testFeedbackAnimations.length === 1 && " +
                "$('dragPreview').hidden && !reviewRowMotion.size"),
            "Reduced motion keeps working drag, drop and a static success indicator.");
        await Click("#undoMove");
        await CdpAsync("Emulation.setEmulatedMedia", new { features = Array.Empty<object>() });
        await Eval<bool>("document.querySelector('#file-1').focus(); true;");
        await KeyAsync(" ", 32);
        await WaitJs("document.querySelector('#file-1').getAttribute('aria-pressed') === 'true'", "keyboard selection");
        await Eval<bool>("document.getElementById('categoryDrawerToggle').focus(); true;");
        await KeyAsync(" ", 32);
        await WaitJs("document.getElementById('categoryDrawer').dataset.open === 'true' && " +
            "document.getElementById('categoryDrawerToggle').getAttribute('aria-expanded') === 'true'",
            "keyboard opens category drawer");
        await Eval<bool>("document.querySelector('#folderAssignment').focus(); true;");
        await WaitJs("document.activeElement.id === 'folderAssignment'", "keyboard focuses category target");
        await KeyAsync(" ", 32);
        await WaitJs("document.querySelector('#undoMessage').textContent.includes('1 份归入 Assignment')", "keyboard move");
        Check(await RowText(MoodleFixture.LongFileName, ".category-cell") == "Assignment", "The original keyboard move still works.");
        await Click("#undoMove");
        Check(_picks == 1 && _fixture.Transfers.IsEmpty && !await Eval<bool>("document.querySelector('#check-2').checked"),
            "All drag operations leave Moodle transfers, the destination picker and the download choice alone.");
        Console.WriteLine("PASS WebView2 pointer drag, hit testing during backing transition, undo, keyboard and reduced motion");
    }

    private async Task DownloadSelectedAsync()
    {
        _fixture.Directories.Clear();
        _fixture.Metadata.Clear();
        await Click("#backToCourses");
        await SetActivity(11, true);
        await SetActivity(13, true);
        await Click("#downloadSelected");
        await WaitForReview(3);
        Check(_fixture.Directories.IsEmpty && _fixture.Metadata.IsEmpty,
            $"Scope change must use zero repeated directory / metadata requests (observed {_fixture.Directories.Count} / {_fixture.Metadata.Count}).");
        Check(await RowText(MoodleFixture.LongFileName, ".category-cell") == "Lab" &&
            await Eval<bool>($"[...state.review.files.values()].some(file => file.fileName === {Js(MoodleFixture.LongFileName)} && file.manual)"),
            "Changing entry points retains manual classification.");
        Check(_fixture.Transfers.IsEmpty, "The selected entry point only scans metadata before confirming.");
        _destination = AccountPath("selected");
        await Click("#chooseLocation");
        await WaitStatus("下载完成");
        Check(!_archivePick && _fixture.Transfers.Order().SequenceEqual([11, 131, 132]), "The selected activity and both folder members were downloaded.");
        CheckDisk(_destination, 11, "Lab");
        CheckDisk(_destination, 131, "Lab");
        CheckDisk(_destination, 132);
        Console.WriteLine("PASS single course → selected: 0 directory / 0 metadata requests; original bytes in classified paths");
    }

    private async Task RetryScanAsync()
    {
        _fixture.FailFolder = true;
        await Click("#navCourses");
        await RefreshCoursesAndWaitAsync();
        await Click("#downloadCourse");
        await WaitForReview(2);
        Check(await Eval<bool>("!document.getElementById('scanFailures').hidden && document.getElementById('scanFailuresTitle').textContent.includes('1')"),
            "Incomplete scan exposes the failed folder.");
        Check(await RowText("Lecture 2.pdf", ".category-cell") == "Lab", "A previous move is visible in the full course list.");
        await Click(RowSelector(2, " input"));
        _fixture.FailFolder = false;
        _fixture.Metadata.Clear();
        await Click("#scanAction");
        await WaitForReview(4);
        Check(_fixture.Metadata.SequenceEqual([13]), "Only the failed folder is queried during scan retry.");
        Check(await Eval<bool>("document.getElementById('scanFailures').hidden && !document.querySelector('#check-2').checked"), "Retry adds folder members and retains existing choices.");
        Check(await RowText("Lecture 2.pdf", ".category-cell") == "Lab", "Retry retains overridden classification.");
        Console.WriteLine("PASS failed folder is retried once; successful metadata and review choices are preserved");
    }

    private async Task RefreshAndPauseScanAsync()
    {
        var reviewId = await Eval<long>("state.review.id");
        await Click("#backToCourses");
        _fixture.Directories.Clear();
        _fixture.Metadata.Clear();
        _fixture.ReversePrimaryDirectory = true;
        await RefreshCoursesAndWaitAsync();
        Check(_fixture.Directories.SequenceEqual([101]) && _fixture.Metadata.IsEmpty,
            "Manual course refresh rereads the visible directory but must not prefetch file metadata.");
        await Click("#navReview");
        Check(await Eval<bool>("document.getElementById('chooseLocation').disabled"), "Old review cannot be confirmed after refreshing courses.");
        _fixture.HoldMetadata = 12;
        await Click("#scanAction");
        await _fixture.MetadataStarted.Task.WaitAsync(TimeSpan.FromSeconds(12));
        await Click("#scanAction");
        await _fixture.MetadataCancelled.Task.WaitAsync(TimeSpan.FromSeconds(12));
        await WaitJs("$('scanNotice').textContent.includes('暂停') && !state.review.scanning", "paused metadata scan");
        Check(_fixture.Metadata.Order().SequenceEqual([11, 12, 13]), "The new scan uses fresh metadata, including the slow resource.");
        _fixture.HoldMetadata = 0;
        _fixture.Metadata.Clear();
        await Click("#scanAction");
        await WaitForReview(4);
        Check(_fixture.Metadata.SequenceEqual([12]), "Resume only reads the interrupted metadata request.");
        _fixture.ReversePrimaryDirectory = false;
        Check(await Eval<long>("state.review.id") == reviewId && await RowText("Lecture 2.pdf", ".category-cell") == "Lab" &&
            !await Eval<bool>("document.querySelector('#check-3').checked") && await Eval<bool>("document.querySelector('#check-2').checked"),
            "Refresh and resume keep choices by file identity even when numeric row IDs are reassigned.");
        Console.WriteLine("PASS explicit refresh invalidates metadata and preserves choices across row reordering; resume reads only the interrupted entry");
    }

    private async Task ArchiveSemesterAsync()
    {
        _fixture.Transfers.Clear();
        await Click("#backToCourses");
        _fixture.Directories.Clear();
        _fixture.Metadata.Clear();
        _fixture.HoldDirectory = 102;
        await Click(".course-entry[data-course='102']");
        await _fixture.DirectoryStarted.Task.WaitAsync(TimeSpan.FromSeconds(12));
        await Click("#organizeSemester");
        await WaitJs("!document.getElementById('reviewView').hidden && state.review.scanning", "in-flight semester scan");
        _fixture.ReleaseDirectory.TrySetResult();
        await WaitForReview(5);
        Check(_fixture.Directories.SequenceEqual([102]) && _fixture.Metadata.SequenceEqual([21]),
            "Semester scan shares the in-flight directory and reads only the missing resource.");
        var originalList = await Eval<long>("state.review.id");
        Check(_picks == 2 && _fixture.Transfers.IsEmpty, "Semester organizer opens the review before choosing a location.");
        await Click("#backToCourses");
        await Click(".course-entry[data-course='101']");
        await WaitForCourse101();
        await Click("#archiveSemester");
        await WaitForReview(5);
        Check(await Eval<long>("state.review.id") == originalList, "Both semester entries share one review.");
        string context = await RowText(MoodleFixture.LongFileName, ".file-context");
        Check(context.Contains(MoodleFixture.PrimaryCourse, StringComparison.Ordinal), "Semester rows identify the source course.");
        await Click("#backToCourses");
        await RefreshCoursesAndWaitAsync();
        await Click("#archiveSemester");
        await WaitForReview(5);
        Check(await Eval<long>("state.review.id") == originalList, "Re-entering the same semester after refresh updates its review in place.");
        _destination = AccountPath("semester");
        await Click("#chooseLocation");
        await WaitStatus("学期归档已生成");
        Check(_archivePick && _fixture.Transfers.Order().SequenceEqual([11, 12, 21, 131, 132]), "Only courses in the current semester were downloaded.");
        CheckDisk(Path.Combine(_destination, "2026-09"), 12, "Lab");
        using var zip = ZipFile.OpenRead(Path.Combine(_destination, "2026-09.zip"));
        Check(zip.Entries.Count == 5, "Only confirmed current-term files are in the archive.");
        foreach (int file in new[] { 11, 12, 21, 131, 132 })
        {
            var entry = zip.Entries.Single(entry => entry.Name == MoodleFixture.Name(file));
            Check(entry.FullName.Count(ch => ch == '/') == 2, "ZIP path uses course and category folders.");
            if (file is 11 or 12 or 21 or 131) Check(entry.FullName.EndsWith("/Lab/" + entry.Name, StringComparison.Ordinal), "ZIP uses the reviewed Lab classification.");
            using var stream = entry.Open();
            using var data = new MemoryStream();
            await stream.CopyToAsync(data);
            Check(data.ToArray().SequenceEqual(MoodleFixture.Bytes(file)), $"Archive bytes match file {file}.");
        }
        Console.WriteLine("PASS semester adds only 1 in-flight directory / 1 metadata request; ZIP and original bytes match");
    }

    private async Task RenewSessionAndRetryAsync()
    {
        _fixture.Transfers.Clear();
        _fixture.ExpireOnFile = true;
        _destination = AccountPath("expired");
        await OpenTwoFileSelectionAsync();
        await Click("#chooseLocation");
        await WaitStatus("会话已过期");
        CheckDisk(_destination, 11, "Lab");
        await Click("#refreshForDownload");
        await WaitJs("document.getElementById('retryDownload')?.disabled === false", "download retry after authenticating again");
        Check(_fixture.Logins.SequenceEqual(["fixture-first", "fixture-first"]), "Expired session uses one new default-account login.");
        await Click("#retryDownload");
        await WaitStatus("下载完成");
        Check(_fixture.Transfers.SequenceEqual([11, 12, 12]), "Already saved files are never transferred during retry.");
        CheckDisk(_destination, 12, "Lab");
        Console.WriteLine("PASS expired session renews the default login and retries only the unsaved file");
    }

    private async Task CancelAndRetryAsync()
    {
        _fixture.Transfers.Clear();
        _fixture.SlowFile = true;
        _destination = AccountPath("cancelled");
        await OpenTwoFileSelectionAsync();
        await Click("#chooseLocation");
        await _fixture.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await Click("#cancelDownload");
        await WaitStatus("下载已取消");
        await _fixture.SlowCancelled.Task.WaitAsync(TimeSpan.FromSeconds(15));
        CheckDisk(_destination, 11, "Lab");
        Check(!Directory.EnumerateFiles(_destination, "*.part", SearchOption.AllDirectories).Any(), "Cancelled transfers leave no partial files.");
        _fixture.SlowFile = false;
        await Click("#retryDownload");
        await WaitStatus("下载完成");
        Check(_fixture.Transfers.SequenceEqual([11, 12, 12]), "Cancellation retry preserves previously completed files.");
        Console.WriteLine("PASS cancellation removes partial data and retries the remaining file");
    }

    private async Task PreviewAsync()
    {
        _fixture.Metadata.Clear();
        await Click("#navCourses");
        await Click(".course-entry[data-course='102']");
        await WaitJs("!!document.querySelector('[data-activity=\"21\"]')", "second course material");
        await Click(".activity-row .item-link");
        await WaitUntil(() => Application.OpenForms.OfType<WorkspacePreviewDialog>().Any(dialog =>
            Descendants(dialog).OfType<WebView2>().Any(preview => preview.Source is { IsFile: true }) &&
            Descendants(dialog).OfType<Label>().All(label => !label.Visible)), "isolated image preview");
        var dialog = Application.OpenForms.OfType<WorkspacePreviewDialog>().Single();
        var viewer = Descendants(dialog).OfType<WebView2>().Single();
        var previewPath = viewer.Source.LocalPath;
        Check(viewer.CoreWebView2.Profile.IsInPrivateModeEnabled && Path.GetExtension(previewPath) == ".png", "Native preview uses a local, isolated WebView.");
        Check(File.ReadAllBytes(previewPath).SequenceEqual(MoodleFixture.Bytes(21)), "Preview copies original bytes.");
        Descendants(dialog).OfType<Button>().Single(button => button.DialogResult == DialogResult.Cancel).PerformClick();
        await WaitUntil(() => dialog.IsDisposed && !File.Exists(previewPath), "return and clean up temporary PNG");
        Check(await Eval<bool>("!document.getElementById('coursesView').hidden && !!document.querySelector('[data-activity=\"21\"]')"), "Returning keeps the same course directory.");

        await Click(".activity-row .item-link");
        await WaitUntil(() => Application.OpenForms.OfType<WorkspacePreviewDialog>().Any(), "reopen preview");
        var reopened = Application.OpenForms.OfType<WorkspacePreviewDialog>().Single();
        Descendants(reopened).OfType<Button>().Single(button => button.DialogResult == DialogResult.OK).PerformClick();
        await WaitForReview(1);
        Check(_fixture.Metadata.IsEmpty, "A successful preview supplies the filename for the single-file review without a metadata query.");
        Check(await RowText("Lab 2.png", ".category-cell") == "Lab", "Preview downloads go through the same review before the picker.");
        Console.WriteLine("PASS native preview isolation, original image bytes, return to the directory, and preview-to-download review");
    }

    private async Task AccountsAsync()
    {
        await Click("#navSettings");
        await WaitJs("document.querySelectorAll('.account-entry').length === 1", "saved account in settings");
        await Click("#accountAdd");
        await SubmitAccount("fixture-second", "fixture-second-pass");
        await WaitJs("document.querySelectorAll('.account-entry').length === 2", "second account saved");
        Check(_fixture.Logins.Count == 2, "Adding another account does not change the active default account.");
        Check(await Eval<bool>("document.querySelector('.account-default').textContent === '设为自动登录' && $('accountPause').matches('.account-entry .actions > :last-child')"),
            "Only the automatic sign-in row shows the final Turn off button.");
        _fixture.Directories.Clear();
        _fixture.Metadata.Clear();
        await Eval<bool>("$('courseSearch').value = $('reviewSearch').value = 'prior account'; true;");
        await Click(".account-default");
        await WaitJs("document.getElementById('accountName').textContent === 'fixture-second' && document.getElementById('connectionStatus').textContent === '已连接'", "second account connected");
        Check(await Eval<bool>("!document.getElementById('navReview').hidden && !state.review && !state.download && !state.overrides.size && !$('courseSearch').value && !$('reviewSearch').value"),
            "An identity change clears the old review, download progress and classifications but keeps the organizer entry.");
        await Click("#navCourses");
        await WaitJs($"document.querySelector('.course-entry strong')?.textContent === {Js(MoodleFixture.OtherAccountCourse)}", "second account's courses");
        await Click("#organizeCourse");
        await WaitForReview(4);
        Check(_fixture.Directories.SequenceEqual([101]) && _fixture.Metadata.Order().SequenceEqual([11, 12, 13]),
            "Account switch fetches its own directory and metadata even when activity IDs match.");
        Check(await RowText(MoodleFixture.LongFileName, ".category-cell") == "Others待确认", "The other account cannot inherit the first account's category for a matching ID.");
        await Click("#navSettings");
        await WaitJs("document.querySelectorAll('.account-entry').length === 2", "settings after switch");
        string row = ".account-entry[data-account='" + _accountStore.Load().DefaultAccount!.Id + "']";
        await Click(row + " .account-edit");
        Check(await Eval<string>("document.getElementById('password').value") == "", "Editing never displays the saved password.");
        await SubmitAccount("fixture-second", "fixture-updated-pass");
        await WaitUntil(() => _fixture.Logins.Contains("fixture-edited"), "updated password used for login");
        await WaitJs("document.getElementById('connectionStatus').textContent === '已连接'", "account connected after editing");
        int signIns = _fixture.Logins.Count;
        await Click(row + " #accountPause");
        await WaitJs("!$('accountPause') && document.querySelectorAll('.account-default').length === 2 && $('connectionStatus').textContent === '需要登录'",
            "turn off automatic sign-in on the account row");
        Check(_accountStore.Load().DefaultAccount is null && _accountStore.Load().Accounts.Count == 2 && _fixture.Logins.Count == signIns,
            "Turning off automatic sign-in keeps both accounts and does not sign in again.");
        await Click(row + " .account-default");
        await WaitJs("$('accountName').textContent === 'fixture-second' && $('connectionStatus').textContent === '已连接'",
            "re-enable automatic sign-in on the same account");
        await Click(row + " .account-delete");
        await Click("#deleteForm button[value=delete]");
        await WaitJs("document.querySelectorAll('.account-entry').length === 1 && document.getElementById('connectionStatus').textContent === '需要登录'", "default account deleted and automatic login paused");
        Check(_accountStore.Load().DefaultAccount is null, "Deleting the default updates the encrypted store.");
        Console.WriteLine("PASS add, turn automatic sign-in off and on, change default, edit and delete accounts; reviews and manual classifications do not cross identities");
    }

    private async Task OpenTwoFileSelectionAsync()
    {
        await Click("#navCourses");
        await WaitForCourse101();
        await SetActivity(11, true);
        await SetActivity(12, true);
        await SetActivity(13, false);
        await Click("#downloadSelected");
        await WaitForReview(2);
    }

    private Task SubmitAccount(string username, string password) => Eval<bool>($$"""
        (() => {
            document.getElementById('username').value = {{Js(username)}};
            document.getElementById('password').value = {{Js(password)}};
            document.getElementById('accountForm').requestSubmit();
            return true;
        })()
        """);

    private Task WaitForCourse101() => WaitJs("!!document.querySelector('.course-entry[data-course=\"101\"][aria-current=true]') && !!document.querySelector('[data-activity=\"13\"]')", "course 101 directory");

    private async Task RefreshCoursesAndWaitAsync()
    {
        // Observe the refresh completion, not a still-visible row from the previous directory.
        await Eval<bool>("""
            window.testCourseRefresh = false;
            window.chrome.webview.addEventListener('message', function onCourses(event) {
                if (event.data.type !== 'courses') return;
                window.testCourseRefresh = true;
                window.chrome.webview.removeEventListener('message', onCourses);
            });
            true;
            """);
        await Click("#refresh");
        await WaitJs("window.testCourseRefresh && document.getElementById('connectionStatus').textContent === '已连接'", "course refresh completed");
        await WaitForCourse101();
    }

    private Task WaitForReview(int count) => WaitJs($"!document.getElementById('reviewView').hidden && document.querySelectorAll('.review-row').length === {count} && !document.getElementById('chooseLocation').disabled", $"review with {count} files");

    private Task WaitStatus(string status) => WaitJs($"document.getElementById('downloadStatus')?.textContent === {Js(status)}", status);

    private async Task SelectMoveRows()
    {
        await Click(RowSelector(1, " .file-button"));
        await Click(RowSelector(2, " .category-cell"));
    }

    private Task SetActivity(int id, bool selected) => Eval<bool>($$"""
        (() => {
            const input = document.querySelector('[data-activity="{{id}}"]');
            if (input.checked !== {{(selected ? "true" : "false")}}) input.click();
            return input.checked;
        })()
        """);

    private Task<string> RowText(string fileName, string selector) => Eval<string>($$"""
        [...document.querySelectorAll('.review-row')].find(row => row.querySelector('.file-name').textContent === {{Js(fileName)}}).querySelector({{Js(selector)}}).textContent
        """);

    private static string RowSelector(int id, string suffix) => $".review-row[data-file='{id}'] {suffix.Trim()}";

    private string AccountPath(string name) => Path.Combine(_root, name);

    private string? PickDestination(string title, bool archive)
    {
        Check(title.Length != 0, "Folder picker received a title.");
        ++_picks;
        _archivePick = archive;
        return _destination is null ? null : Directory.CreateDirectory(_destination).FullName;
    }

    private static void CheckDisk(string destination, int file, string? category = null)
    {
        var path = Directory.EnumerateFiles(destination, MoodleFixture.Name(file), SearchOption.AllDirectories).Single();
        if (category is not null) Check(Path.GetFileName(Path.GetDirectoryName(path)) == category, $"File {file} uses the category {category} on disk.");
        Check(File.ReadAllBytes(path).SequenceEqual(MoodleFixture.Bytes(file)), $"Original bytes match file {file} on disk.");
    }

    private async Task Click(string selector)
    {
        if (selector == "#undoMove") await WaitJs("!pendingCategory", "category receipt before undo");
        bool clicked = await Eval<bool>($$"""
            (() => {
                const node = document.querySelector({{Js(selector)}});
                if (!node || node.disabled || !node.getClientRects().length) return false;
                node.click();
                return true;
            })()
            """);
        Check(clicked, "Control unavailable: " + selector);
        if (selector == "#undoMove") await WaitJs("!pendingCategory", "undo receipt");
    }

    private async Task ClickCategoryAsync(string selector)
    {
        if (!await Eval<bool>("document.getElementById('categoryDrawerToggle').getAttribute('aria-expanded') === 'true'"))
        {
            await Click("#categoryDrawerToggle");
            await WaitJs("document.getElementById('categoryDrawer').dataset.open === 'true'", "category drawer opens before choosing a destination");
        }
        await Click(selector);
        await WaitJs("!pendingCategory", "category receipt");
    }

    private async Task StartDragAsync(int file, string target)
    {
        string handle = RowSelector(file, ".drag-handle");
        _browser.Focus();
        await Eval<bool>($"document.querySelector({Js(handle)}).scrollIntoView({{ block: 'nearest' }}); true;");
        await WaitJs($$"""
            (() => { const h = document.querySelector({{Js(handle)}}), r = h?.getBoundingClientRect();
                return r && document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2)?.closest('.drag-handle') === h; })()
            """, "visible drag handle receives pointer input");
        await Eval<bool>("window.testDrawerWasOpen = document.getElementById('categoryDrawer').dataset.open === 'true'; true;");
        await MouseAsync("mouseMoved", handle);
        await MouseAsync("mousePressed", handle);
        await WaitJs($"reviewDrag?.row?.dataset.file === '{file}'", "drag handle captured the pointer");
        await MouseAsync("mouseMoved", "#categoryDrawerToggle", true);
        try
        {
            await WaitJs("reviewDrag?.active && document.getElementById('categoryDrawer').dataset.open === 'true' && " +
                "document.getElementById('categoryDrawerToggle').getAttribute('aria-expanded') === 'true'",
                "category drawer opens after crossing the drag threshold");
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(ex.Message + "\nPointer trace: " + await Eval<string>("JSON.stringify(window.testDragTrace)"), ex);
        }
        await MouseAsync("mouseMoved", target, true);
    }

    private Task<bool> ArmDrawerMotionProbeAsync(string? target = null) => Eval<bool>($$"""
        (() => {
            window.drawerFrames = null;
            const drawer = $('categoryDrawer');
            const panel = $('categoryDrawerPanel');
            const selector = {{(target is null ? "null" : Js(target))}};
            const observer = new MutationObserver(() => {
                if (drawer.dataset.open !== 'true') return;
                observer.disconnect();
                const start = performance.now(), frames = [];
                function paint(time) {
                    const style = getComputedStyle(panel);
                    const opacity = Number(style.opacity);
                    const target = selector && document.querySelector(selector);
                    const rect = target?.getBoundingClientRect();
                    const hit = rect && style.transform === 'none' && !panel.inert && !target.disabled &&
                        target.contains(document.elementFromPoint(rect.x + rect.width / 2, rect.y + rect.height / 2));
                    frames.push([Math.max(0, time - start), opacity, hit ? 1 : 0]);
                    // Chromium can start the transition one frame after this observer runs.
                    // Sample the real terminal opacity instead of stopping at the nominal CSS duration.
                    if (opacity !== 1 && performance.now() - start < 1000) requestAnimationFrame(paint);
                    else window.drawerFrames = frames;
                }
                requestAnimationFrame(paint);
            });
            observer.observe(drawer, { attributes: true, attributeFilter: ['data-open'] });
            return true;
        })()
        """);

    private Task<bool> ArmDragRowMotionProbeAsync() => Eval<bool>("""
        (() => {
            window.testDragRowMotion = [];
            const animate = Element.prototype.animate;
            Element.prototype.animate = function(keyframes, options) {
                const id = this.id === 'dragPreview' ? 'ghost' : this.dataset.file;
                const rect = id && this.getBoundingClientRect();
                const animation = animate.call(this, keyframes, options);
                if (id) {
                    const record = { id, top: rect.top, width: rect.width, frames: [] };
                    const element = this;
                    window.testDragRowMotion.push(record);
                    const sample = () => {
                        if (!element.isConnected || animation.playState !== 'running') return;
                        const bounds = element.getBoundingClientRect();
                        record.frames.push([animation.effect.getComputedTiming().progress,
                            bounds.top, bounds.width, Number(getComputedStyle(element).opacity)]);
                        requestAnimationFrame(sample);
                    };
                    requestAnimationFrame(sample);
                }
                return animation;
            };
            return true;
        })()
        """);

    private async Task<double[][]> ReadDrawerMotionProbeAsync()
    {
        await WaitJs("window.drawerFrames !== null", "real WebView2 drawer frame samples");
        return await Eval<double[][]>("window.drawerFrames");
    }

    private async Task MouseAsync(string type, string selector, bool held = false, bool right = false)
    {
        double[] point = await Eval<double[]>($$"""
            (() => {
                const r = document.querySelector({{Js(selector)}}).getBoundingClientRect();
                const x = r.x + r.width / 2, y = r.y + r.height / 2;
                return x > 0 && y > 0 && x < innerWidth && y < innerHeight ? [x, y] : [];
            })()
            """);
        Check(point.Length == 2, "Mouse target is outside viewport: " + selector);
        await MouseAtAsync(type, point[0], point[1], held, right);
    }

    private Task<string> MouseAtAsync(string type, double x, double y, bool held = false, bool right = false) =>
        CdpAsync("Input.dispatchMouseEvent", new
        {
            type, x, y, button = type == "mouseMoved" ? "none" : right ? "right" : "left",
            buttons = held || type == "mousePressed" ? (right ? 2 : 1) : 0, clickCount = type == "mouseMoved" ? 0 : 1
        });

    private async Task KeyAsync(string key, int code, int modifiers = 0)
    {
        string keyCode = key == " " ? "Space" : key;
        string? text = key switch { " " => " ", "Enter" => "\r", _ => null };
        await CdpAsync("Input.dispatchKeyEvent", new { type = "rawKeyDown", key, code = keyCode, windowsVirtualKeyCode = code, modifiers });
        if (text is not null)
            await CdpAsync("Input.dispatchKeyEvent", new { type = "char", key, code = keyCode, text, unmodifiedText = text, windowsVirtualKeyCode = code, modifiers });
        await CdpAsync("Input.dispatchKeyEvent", new { type = "keyUp", key, code = keyCode, windowsVirtualKeyCode = code, modifiers });
    }

    private Task<string> CdpAsync(string method, object parameters) => _browser.CoreWebView2
        .CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(parameters)).WaitAsync(TimeSpan.FromSeconds(7));

    private Task Change(string selector, string value) => Eval<bool>($$"""
        (() => {
            const node = document.querySelector({{Js(selector)}});
            node.value = {{Js(value)}};
            node.dispatchEvent(new Event('change', { bubbles: true }));
            return true;
        })()
        """);

    private async Task WaitJs(string condition, string description)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        try { while (!await Eval<bool>("Boolean(" + condition + ")")) await Task.Delay(35, timeout.Token); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            var text = await Eval<string>("document.body.innerText.slice(0, 660)");
            string viewport = await Eval<string>("`${window.innerWidth}x${window.innerHeight} @ ${window.devicePixelRatio}`");
            string review = await Eval<string>("JSON.stringify({id:state.review?.id,revision:state.review?.revision,scanning:state.review?.scanning,needsRefresh:state.review?.needsRefresh,error:state.review?.error,picking:state.picking,keys:state.review?[...state.review.files.values()].map(f=>[f.id,f.key,f.pendingMetadata]):[],pending:state.pendingReview?.id})");
            throw new TimeoutException($"Timed out waiting for {description}. Viewport: {viewport}. Metadata: {string.Join(',', _fixture.Metadata)}. Review: {review}. Workspace text:\n{text}");
        }
    }

    private static async Task WaitUntil(Func<bool> condition, string description)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { while (!condition()) await Task.Delay(35, timeout.Token); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { throw new TimeoutException("Timed out waiting for " + description); }
    }

    private async Task<T> Eval<T>(string script, int timeoutSeconds = 7)
    {
        var result = await _browser.CoreWebView2.ExecuteScriptWithResultAsync(script).WaitAsync(TimeSpan.FromSeconds(timeoutSeconds));
        Check(result.Succeeded, "WebView JavaScript execution failed: " + script);
        return JsonSerializer.Deserialize<T>(result.ResultAsJson)!;
    }

    private static IEnumerable<Control> Descendants(Control root) => root.Controls.Cast<Control>()
        .SelectMany(control => Descendants(control).Prepend(control));

    private static string Js(string value) => JsonSerializer.Serialize(value);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    internal async Task RunFirstRunScenariosAsync(string? captureDirectory = null)
    {
        string suite = Directory.CreateDirectory(AccountPath("first-run-suite")).FullName;
        CheckFirstRunStore(suite);
        if (captureDirectory is not null) Directory.CreateDirectory(captureDirectory);
        var install = Directory.CreateDirectory(Path.Combine(suite, "模拟 安装位置", "Agent"));
        File.WriteAllText(Path.Combine(install.FullName, "MoodleCourseDownloader.Agent.exe"), "Fixture only; never executed");
        File.WriteAllText(Path.Combine(install.FullName, "AGENT-SETUP.md"), "Fixture only");
        var clipboard = new List<string>();
        int picks = 0, calls = 0;
        WorkspaceScenarios Open(string root, string profile, MoodleFixture fixture, string? accountPath = null,
            Func<WorkspaceManualLogin?>? manual = null, bool installed = true,
            Action? onRequest = null)
        {
            var progress = new FirstRunStore(root);
            var initial = progress.Start();
            var store = new AccountStore(accountPath ?? Path.Combine(root, "accounts.dpapi"));
            return new(root, null, fixture, store, profile, WorkspaceCatalogTiming.Default with { Background = false },
                pick: (_, _) => { picks++; return null; },
                moodleOpen: cookies => new FirstRunHttp(fixture.Open(cookies), () => { Interlocked.Increment(ref calls); onRequest?.Invoke(); }),
                agentSetup: new(installed ? install.Parent!.FullName : root), agentClipboard: clipboard.Add,
                firstRunStore: progress, firstRun: initial, manualLogin: manual);
        }

        string fresh = Path.Combine(suite, "fresh");
        var moodle = new MoodleFixture();
        int loggedBeforeSave = 0;
        await RunZipWindowAsync(Open(fresh, "profile-first", moodle, onRequest: () =>
        {
            if (!File.Exists(Path.Combine(fresh, "accounts.dpapi"))) Interlocked.Increment(ref loggedBeforeSave);
        }), async ui =>
        {
            await ui.WaitForFirstRun("account");
            Check(await ui.Eval<bool>("$('coursesHeading').closest('header').nextElementSibling === $('firstRun') && " +
                "$('firstRun').parentNode === $('coursesView') && views.size === 5 && !document.querySelector('dialog[open]')"),
                "The guide is part of My courses, not a modal, page or nav item.");
            await ui.CaptureFirstRunAsync(captureDirectory, "first-use-home.png");
            // The previous test window can return focus to the runner's main window.
            ui.Form.Activate();
            ui._browser.Focus();
            await ui.CdpAsync("Emulation.setFocusEmulationEnabled", new { enabled = true });
            await ui.CdpAsync("Runtime.evaluate", new
            {
                expression = "new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true))))",
                awaitPromise = true
            });
            await ui.Eval<bool>("$('firstRunUsername').focus(); true;");
            await ui.WaitJs("document.hasFocus() && document.activeElement === $('firstRunUsername')", "focused first-run account field");
            await ui.KeyAsync("Tab", 9);
            await ui.WaitJs("document.activeElement === $('firstRunPassword')", "Tab reaches the password from the account field");
            await ui.FillFirstRunCredentialsAsync("fixture-first", "fixture-invalid-pass");
            await ui.KeyAsync("Enter", 13);
            await ui.WaitJs("state.session.status === 'signin' && $('firstRunAccountStatus').textContent.includes('未登录') && !firstRun.saving", "wrong password settles as saved, not signed in");
            Check(loggedBeforeSave == 0 && ui._accountStore.Load().DefaultAccount is not null &&
                !System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(fresh, "accounts.dpapi"))).Contains("fixture-invalid-pass", StringComparison.Ordinal) &&
                await ui.Eval<bool>("$('firstRunPassword').value === '' && !$('firstRunRetryLogin').hidden"), "Save happens before verification, uses DPAPI and clears the form.");

            moodle.Offline = true;
            await ui.Click("#firstRunRetryLogin");
            await ui.WaitJs("state.session.status === 'unavailable' && $('firstRunAccountStatus').textContent.includes('未登录')", "an offline retry does not turn a saved account into a sign-in");
            moodle.Offline = false;
            await ui.Click("#firstRunChangePassword");
            Check(await ui.Eval<bool>("document.activeElement === $('firstRunPassword') && $('firstRunUsername').readOnly"), "Password editing focuses the password without changing usernames.");
            await ui.FillFirstRunCredentialsAsync("fixture-first", "fixture-first-pass");
            await ui.Click("#firstRunSaveAccount");
            await ui.WaitForCourse101();
            await ui.WaitJs("$('firstRunAccountStatus').dataset.kind === 'success' && $('firstRunAccountStatus').textContent === '已登录 Moodle'", "correct password is verified online");
            Check(moodle.Logins.SequenceEqual(["fixture-first"]) && loggedBeforeSave == 0, "New password produces a live Moodle login.");

            await ui.Click("#firstRunNext");
            await ui.WaitForFirstRun("agent");
            Check(await ui.Eval<bool>("document.activeElement.id === 'firstRunAgentHeading' && $('firstRunAgentHarness').options.length === 5"), "Agent step is focused and reuses all existing templates.");
            await ui.Change("#firstRunAgentHarness", "codex");
            await ui.Click("#firstRunCopyConfig");
            await WaitUntil(() => clipboard.Count == 1, "copy existing template from home");
            Check(clipboard[0].Contains("[mcp_servers.xmum-moodle]", StringComparison.Ordinal) && clipboard[0].Contains("模拟 安装位置", StringComparison.Ordinal), "Home setup uses the existing absolute-path template.");
            await ui.Click("#firstRunCopyForAi");
            await WaitUntil(() => clipboard.Count == 2, "copy existing AI guide from home");
            Check(clipboard[1].Contains("AGENT-SETUP.md", StringComparison.Ordinal) && clipboard[1].Contains("不要查询 Moodle", StringComparison.Ordinal) &&
                clipboard[1].Contains("只确认能发现 xmum-moodle 工具", StringComparison.Ordinal), "Home setup asks only for tool discovery, without a receipt or Moodle queries.");

            int beforeAgent = Volatile.Read(ref calls);
            Check(await ui.Eval<bool>("!$('firstRunVerifyAgent') && $('agentConnectionStatus').textContent === 'Agent未连接' && $('firstRunNext').textContent === '跳过 Agent'"),
                "A copied configuration or selection does not connect; there is no verification button.");
            var connections = new AgentConnections(install.FullName);
            using (var stop = new CancellationTokenSource())
            {
                var dsh = connections.PublishAsync("dsh-mcp-client", stop.Token);
                try
                {
                    await ui.WaitJs("$('agentConnectionStatus').textContent === 'DeepSeek Harness已连接' && $('firstRunNext').textContent !== '跳过 Agent'", "the desktop observes an active local DSH connection");
                    var custom = connections.PublishAsync("Custom fixture", stop.Token);
                    try
                    {
                        await ui.WaitJs("$('agentConnectionStatus').textContent === 'Custom fixture、DeepSeek Harness已连接'", "unknown harnesses share the same single status line");
                        await ui.Click("#navSettings");
                        await ui.WaitJs("state.view === 'settings' && $('agentConnectionStatus').hasAttribute('data-connected')", "leaving onboarding does not disconnect the Agent");
                        await ui.SetInterfaceLanguageAsync(UiStrings.English);
                        await ui.Click("#openFirstRun");
                        await ui.WaitForFirstRun("agent");
                        await ui.CheckFirstRunNarrowAsync();
                        await ui.WaitJs("""
                            (() => {
                                const status = $('agentConnectionStatus');
                                const names = $('agentConnectionNames');
                                const label = $('agentConnectionLabel');
                                const range = document.createRange();
                                range.selectNodeContents(label);
                                const text = range.getBoundingClientRect();
                                const row = status.getBoundingClientRect();
                                return status.textContent === 'Custom fixture, DeepSeek Harness connected' &&
                                    names.scrollWidth > names.clientWidth && text.width > 0 &&
                                    text.left >= row.left - 1 && text.right <= Math.min(row.right, innerWidth) + 1;
                            })()
                            """, "narrow connected status truncates long names but keeps the state word visible");
                        await ui.Eval<bool>("toast(''); $('firstRunAgentHeading').scrollIntoView({block:'start'}); true;");
                        await ui.CaptureFirstRunAsync(captureDirectory, "first-use-agent-narrow.png");
                    }
                    finally { stop.Cancel(); await custom; }
                }
                finally { stop.Cancel(); await dsh; }
            }
            await ui.WaitJs("$('agentConnectionStatus').textContent === 'Agent not connected' && !$('agentConnectionStatus').hasAttribute('data-connected')", "closing the Agent endpoints clears the status without a timeout challenge");
            Check(Volatile.Read(ref calls) == beforeAgent && !File.ReadAllText(Path.Combine(fresh, "first-run.json")).Contains("Custom fixture", StringComparison.Ordinal),
                "Observing connections does not query Moodle or persist client identities.");
            await ui.Eval<bool>("$('firstRunCollapse').focus(); true;");
            await ui.KeyAsync("Enter", 13);
            await ui.WaitJs("$('firstRun').hidden && state.view === 'courses' && document.activeElement.id === 'coursesHeading'", "closing the card returns keyboard focus to My courses");
            Check(new FirstRunStore(fresh).Start() == new FirstRunProgress(FirstRunStep.Agent, FirstRunEnd.Pending), "Closing isn't a skip.");
            await ui.Click("#navSettings");
            await ui.Click("#openFirstRun");
            await ui.WaitForFirstRun("agent");
        });
        Console.WriteLine("PASS first-run home: keyboard flow, DPAPI before login, wrong password, offline retry, password change, and live Agent status without Moodle requests or codes.");

        await RunZipWindowAsync(Open(fresh, "profile-reopen", moodle), async ui =>
        {
            await ui.WaitForFirstRun("agent");
            await ui.WaitForCourse101();
            Check(await ui.Eval<bool>("document.documentElement.lang === 'en' && $('firstRunHeading').textContent === 'First-time setup'"), "Unfinished setup and language survive a new window.");
            Check(await ui.Eval<bool>("$('agentConnectionStatus').textContent === 'Agent not connected' && $('firstRunNext').textContent === 'Skip Agent'"),
                "No previously connected client is restored from onboarding progress.");
            await ui.Click("#firstRunNext");
            await ui.WaitForFirstRun("location");
            Check(await ui.Eval<bool>("$('firstRunCourse').value === '' && $('firstRunOpenLocations').disabled"), "Location requires an explicit course choice.");
            int beforeLocation = Volatile.Read(ref calls);
            await ui.Change("#firstRunCourse", "102");
            await ui.Click("#firstRunOpenLocations");
            await ui.WaitJs("state.view === 'review' && state.review?.courses[0]?.id === 102 && $('libraryPanel').open && " +
                "!$('libraryPanel').hidden && document.activeElement === $('libraryPanel').querySelector('summary')", "match the course reply and focus its existing location panel");
            Check(picks == 0 && moodle.Transfers.IsEmpty && Volatile.Read(ref calls) == beforeLocation &&
                !Directory.Exists(Path.Combine(fresh, "library")), "Jumping to a location does not call a picker, fetch Moodle data or save a path.");
            await ui.CaptureFirstRunAsync(captureDirectory, "first-use-existing-location-panel.png");
            await ui.Click("#navCourses");
            await ui.WaitForFirstRun("location");
        });

        moodle.Offline = true;
        await RunZipWindowAsync(Open(fresh, "profile-offline", moodle), async ui =>
        {
            await ui.WaitForFirstRun("location");
            await ui.WaitJs("state.session.status === 'unavailable' && state.courses.length > 0 && $('firstRunLocationFields').hidden", "cached courses without a live login cannot open locations through onboarding");
            await ui.Click("#firstRunFinish");
            await ui.WaitJs("$('firstRun').hidden", "finish dismisses the card");
        });
        Check(new FirstRunStore(fresh).Start() == new FirstRunProgress(FirstRunStep.Location, FirstRunEnd.Completed), "Finish persists only the terminal state and current step.");
        await RunZipWindowAsync(Open(fresh, "profile-completed", moodle), async ui =>
        {
            await ui.WaitForFirstRunStartup("state.session.status === 'unavailable' && $('firstRun').hidden", "completed guide does not reappear on startup");
            await ui.Click("#navSettings");
            await ui.Click("#openFirstRun");
            await ui.WaitForFirstRun("account");
            await ui.Click("#firstRunNext");
            await ui.WaitForFirstRun("agent");
        });
        Check(new FirstRunStore(fresh).Start()?.End is FirstRunEnd.Completed, "Explicitly reopening does not revive automatic display.");
        Console.WriteLine("PASS first-run resume and routing: collapse/reopen, persisted progress and language, narrow layout, matched course locations, cached login rejection, and completed state.");

        string empty = Path.Combine(suite, "empty");
        await RunZipWindowAsync(Open(empty, "profile", new() { EmptyCourses = true }, installed: false), async ui =>
        {
            await ui.WaitForFirstRun("account");
            await ui.FillFirstRunCredentialsAsync("fixture-first", "fixture-first-pass");
            await ui.Click("#firstRunSaveAccount");
            await ui.WaitJs("state.session.status === 'empty' && $('firstRunAccountStatus').dataset.kind === 'success'", "an empty course list still proves sign-in");
            await ui.Click("#firstRunNext");
            await ui.WaitForFirstRun("agent");
            Check(await ui.Eval<bool>("$('firstRunCopyForAi').disabled && $('firstRunCopyConfig').disabled && !$('firstRunAgentUnavailable').hidden"), "Missing Agent disables only the optional Agent controls.");
            await ui.Click("#firstRunNext");
            await ui.WaitForFirstRun("location");
            Check(await ui.Eval<bool>("$('firstRunLocationFields').hidden && $('firstRunLocationStatus').textContent.includes('暂无课程')"), "No courses is separate from no sign-in.");
            await ui.Click("#firstRunSkip");
            await ui.WaitJs("$('firstRun').hidden", "explicit skip hides setup");
        });
        await RunZipWindowAsync(Open(empty, "profile-after-skip", new() { EmptyCourses = true }), async ui =>
            await ui.WaitForFirstRunStartup("$('firstRun').hidden", "explicit skip persists across windows"));

        int manualCount = 0;
        string manual = Path.Combine(suite, "manual");
        await RunZipWindowAsync(Open(manual, "profile", new(), manual: () => ++manualCount == 1 ? null :
            new([new("MoodleSession", "fixture-manual", "/", null, true)], new(ProbeStatus.NoCourses))), async ui =>
        {
            await ui.WaitForFirstRun("account");
            await ui.Click("#firstRunManualLogin");
            await WaitUntil(() => manualCount == 1, "existing manual login flow was invoked");
            Check(await ui.Eval<bool>("state.session.status === 'signin'"), "Cancelling manual sign-in does not verify an account.");
            await ui.Click("#firstRunManualLogin");
            await ui.WaitJs("state.session.status === 'empty' && state.session.manual && $('firstRunAccountStatus').dataset.kind === 'success'", "existing manual sign-in confirms an accepted session");
            Check(!File.Exists(Path.Combine(manual, "accounts.dpapi")), "Manual login does not create an automatic-login account.");
        });

        string failure = Directory.CreateDirectory(Path.Combine(suite, "save-failure")).FullName;
        string blocker = Path.Combine(failure, "cannot-create-vault-directory");
        File.WriteAllText(blocker, "fixture file");
        int beforeFailure = Volatile.Read(ref calls);
        await RunZipWindowAsync(Open(failure, "profile", new(), accountPath: Path.Combine(blocker, "accounts.dpapi")), async ui =>
        {
            await ui.WaitForFirstRun("account");
            await ui.FillFirstRunCredentialsAsync("fixture-first", "fixture-first-pass");
            await ui.Click("#firstRunSaveAccount");
            await ui.WaitJs("$('firstRunAccountStatus').dataset.kind === 'warning' && !firstRun.saving", "vault write failure has its own state");
            Check(await ui.Eval<bool>("!state.session.hasSession && $('firstRunPassword').value === ''"), "A failed save clears the password and never verifies.");
            Check(Volatile.Read(ref calls) == beforeFailure && File.ReadAllText(blocker) == "fixture file", "A failed password write does not call Moodle or alter the blocked path.");
        });
        string legacy = Directory.CreateDirectory(Path.Combine(suite, "legacy-window", "WorkspaceWebView")).Parent!.FullName;
        await RunZipWindowAsync(Open(legacy, "profile", new()), async ui =>
        {
            await ui.WaitForFirstRunStartup("state.session.status === 'signin' && $('firstRun').hidden", "upgrade users aren't auto-enrolled");
            await ui.Click("#navSettings");
            await ui.Click("#openFirstRun");
            await ui.WaitForFirstRun("account");
        });
        Console.WriteLine("PASS first-run edge cases: old-profile suppression, explicit skip, empty course list, native manual-login bridge, unavailable Agent, and vault write failure.");
    }

    private static void CheckFirstRunStore(string suite)
    {
        foreach (string marker in new[] { "accounts.dpapi", "session.dpapi", "preferences.json", "Logs/runtime-fixture.jsonl",
            "WorkspaceWebView/Default", "WebView2/Default", "CourseCatalog/fixture", "CourseLibrary/fixture", "DeepOrganize/fixture" })
        {
            string root = Path.Combine(suite, "old-" + marker.Split('/')[0]);
            string path = Path.Combine(root, marker);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "old marker only");
            Check(new FirstRunStore(root).Start() is null && !File.Exists(Path.Combine(root, "first-run.json")), "Existing data suppresses setup: " + marker);
        }
        string pending = Directory.CreateDirectory(Path.Combine(suite, "fresh-marker", "Logs")).Parent!.FullName;
        var store = new FirstRunStore(pending);
        Check(store.Start() == new FirstRunProgress(FirstRunStep.Account, FirstRunEnd.Pending), "An empty log directory is not prior use.");
        File.WriteAllText(Path.Combine(pending, "Logs", "runtime-after-first.jsonl"), "new log");
        Check(store.Start()?.End is FirstRunEnd.Pending, "A pending marker takes priority over files created later.");
        Check(store.Save(new(FirstRunStep.Agent, FirstRunEnd.Skipped)) && store.Save(new(FirstRunStep.Location, FirstRunEnd.Pending)) &&
            store.Start()?.End is FirstRunEnd.Skipped, "Progress from a second window can't revive a skipped guide.");
        string progress = Path.Combine(pending, "first-run.json");
        using var disk = JsonDocument.Parse(File.ReadAllBytes(progress));
        Check(disk.RootElement.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["end", "step"]), "The marker stores only the step and end state.");
        File.WriteAllText(progress, "invalid state");
        Check(store.Start() is null && File.ReadAllText(progress) == "invalid state", "An invalid marker is neither overwritten nor treated as fresh.");
        string blocked = Path.Combine(suite, "blocked-first-run");
        File.WriteAllText(blocked, "not a directory");
        // The workspace can operate with a missing/unwritable first-run store.
        var unavailable = new FirstRunStore(blocked);
        _ = unavailable.Start();
        Check(!unavailable.Save(new(FirstRunStep.Account, FirstRunEnd.Pending)), "Unwritable store is a recoverable failure.");
        Console.WriteLine("PASS first-run storage: old markers, pending precedence, concurrent terminal state, corrupt state, and unwritable path.");
    }

    private Task WaitForFirstRunStartup(string condition, string description) => WaitJs(
        "document.documentElement?.hasAttribute('data-language-ready') && typeof state !== 'undefined' && " +
        "state.session.status !== 'loading' && " + condition, description);

    private Task WaitForFirstRun(string step) => WaitForFirstRunStartup("state.view === 'courses' && !$('firstRun').hidden && " +
        $"firstRun.step === {Js(step)} && document.querySelector('#firstRun [aria-current=step]').dataset.step === {Js(step)}", "first-run " + step);

    private Task<bool> FillFirstRunCredentialsAsync(string username, string password) => Eval<bool>($$"""
        $('firstRunUsername').value = {{Js(username)}};
        $('firstRunPassword').value = {{Js(password)}};
        true;
        """);

    private async Task CheckFirstRunNarrowAsync()
    {
        Form.ClientSize = new Size(720, 535);
        _browser.ZoomFactor = 2;
        await WaitJs("innerWidth < 430 && $('firstRunAgentHeading').textContent === 'Connect an AI client'", "narrow English setup");
        Check(await Eval<bool>("""
            (() => {
                const card = $('firstRun').getBoundingClientRect();
                return card.right <= innerWidth + 1 && [...$('firstRun').querySelectorAll('button, input, select')]
                    .filter(node => node.getClientRects().length)
                    .every(node => node.getBoundingClientRect().right <= card.right + 1 && node.getBoundingClientRect().left >= card.left - 1);
            })()
            """), "English controls wrap without horizontal overflow.");
    }

    private async Task CaptureFirstRunAsync(string? directory, string name)
    {
        if (directory is null) return;
        await using var file = File.Create(Path.Combine(directory, name));
        await _browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, file);
    }

    private sealed class FirstRunHttp(HttpMessageHandler handler, Action onRequest) : DelegatingHandler(handler)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onRequest();
            return base.SendAsync(request, cancellationToken);
        }
    }
}

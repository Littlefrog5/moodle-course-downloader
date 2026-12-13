using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed partial class WorkspaceForm : Form
{
    private const string WorkspaceHost = "moodle-workspace.example";
    private const string WorkspaceUri = "https://" + WorkspaceHost + "/index.html";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static Dictionary<string, (string Headers, byte[] Bytes)> LoadWorkspaceResources(string directory)
    {
        var files = new Dictionary<string, (string, byte[])>(StringComparer.Ordinal);
        foreach (string name in WorkspaceProtocol.Resources)
        {
            string type = Path.GetExtension(name) switch
            {
                ".html" => "text/html", ".css" => "text/css", ".js" => "text/javascript",
                ".svg" => "image/svg+xml", _ => throw new InvalidDataException()
            };
            files.Add($"https://{WorkspaceHost}/{name}",
                ($"Content-Type: {type}; charset=utf-8\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store",
                 File.ReadAllBytes(Path.Combine(directory, name))));
        }
        return files;
    }

    private readonly WebView2 _browser = new() { Dock = DockStyle.Fill };
    private readonly MoodleClient _client;
    private readonly AccountStore _accountStore;
    private readonly SessionStore _sessionStore;
    private readonly CoursePreferencesStore _preferencesStore;
    private readonly Func<DateOnly> _today;
    private readonly Func<string, bool, string?> _pickDestination;
    private readonly Func<string, bool> _openMoodleLocation;
    private readonly string _profileDirectory;
    private readonly string _workspaceDirectory;
    private readonly System.Windows.Forms.Timer _startupTimer;
    private bool _startupFailed;
    private bool _rendered;
    private long _pickerRequestId;
    private CancellationTokenSource _identity = new();
    private bool _pageReady;
    private bool _nativeDialogOpen;
    private bool _closing;
    private bool _closeAfterDownload;

    internal WorkspaceForm(DiagnosticLog diagnosticLog, FirstRunStore firstRunStore, FirstRunProgress? firstRun)
        : this(new(), new(), new(), new(), diagnosticLog: diagnosticLog, firstRunStore: firstRunStore, firstRun: firstRun) { }

    internal WorkspaceForm(MoodleClient client, AccountStore accountStore, SessionStore sessionStore,
        CoursePreferencesStore preferencesStore, Func<DateOnly>? today = null,
        Func<string, bool, string?>? pickDestination = null, string? profileDirectory = null,
        CourseCatalogStore? catalogStore = null, WorkspaceCatalogTiming? catalogTiming = null,
        CourseLibraryStore? libraryStore = null, Func<int, bool>? confirmZipRead = null,
        Func<string, string?>? pickZipArchive = null, Func<string, bool>? openMoodleLocation = null,
        Func<CoursePreviewKind, string?>? pickPreviewApplication = null, ExternalCoursePreview? externalCoursePreview = null,
        DeepOrganizeRegistry? deepRegistry = null, TimeProvider? deepClock = null, Func<string?>? deepResultPicker = null,
        Action<string>? deepClipboard = null, Action? deepBeforeReceipt = null,
        DiagnosticLog? diagnosticLog = null, Func<string?>? pickLogArchive = null,
        AgentSetup? agentSetup = null, Action<string>? agentClipboard = null,
        FirstRunStore? firstRunStore = null, FirstRunProgress? firstRun = null,
        Func<WorkspaceManualLogin?>? manualLogin = null, string? workspaceDirectory = null, int startupTimeoutMs = 30_000,
        Func<int, int, bool>? confirmDeepRead = null)
    {
        _client = client;
        _workspaceDirectory = workspaceDirectory ?? Path.Combine(AppContext.BaseDirectory, "Workspace");
        _startupTimer = new() { Interval = startupTimeoutMs };
        _startupTimer.Tick += (_, _) =>
        {
            if (_closing || _rendered || _startupFailed) return;
            _diagnosticLog?.Record(DiagnosticEvent.Workspace, DiagnosticState.Failed, reason: DiagnosticReason.PageLoadFailed);
            ShowStartupError(L("app.startFailed"));
        };
        _accountStore = accountStore;
        _sessionStore = sessionStore;
        _preferencesStore = preferencesStore;
        _preferences = _preferencesStore.Load();
        _diagnosticLog = diagnosticLog;
        _pickLogArchive = pickLogArchive ?? PickDiagnosticArchive;
        _agentSetup = agentSetup ?? AgentSetup.ForCurrentUser(AppContext.BaseDirectory);
        _agentConnections = new(_agentSetup.Directory);
        _agentClipboard = agentClipboard ?? Clipboard.SetText;
        _firstRunStore = firstRunStore;
        _firstRun = firstRun;
        _firstRunVisible = firstRun is { End: FirstRunEnd.Pending };
        _manualLogin = manualLogin ?? ShowSchoolLogin;
        _pickPreviewApplication = pickPreviewApplication ?? PickPreviewApplication;
        _externalCoursePreview = externalCoursePreview ?? new();
        _deepRegistry = deepRegistry ?? new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MoodleCourseDownloader", "DeepOrganize"));
        _deepClock = deepClock ?? TimeProvider.System;
        _deepResultPicker = deepResultPicker ?? PickDeepResult;
        _deepClipboard = deepClipboard ?? Clipboard.SetText;
        _confirmDeepRead = confirmDeepRead ?? ((total, missing) => MessageBox.Show(this,
            T("deep.confirmRead", total, total - missing, missing), T("deep.content"), MessageBoxButtons.OKCancel,
            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.OK);
        _deepBeforeReceipt = deepBeforeReceipt;
        _deepTimer = new() { Interval = 1000 };
        _deepTimer.Tick += async (_, _) => await RefreshDeepIndexAsync();
        _today = today ?? (() => DateOnly.FromDateTime(DateTime.Today));
        _pickDestination = pickDestination ?? PickDestination;
        _confirmZipRead = confirmZipRead ?? ConfirmZipRead;
        _pickZipArchive = pickZipArchive ?? PickZipArchive;
        _openMoodleLocation = openMoodleLocation ?? TryOpen;
        _profileDirectory = profileDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MoodleCourseDownloader", "WorkspaceWebView");
        _catalogStore = catalogStore ?? new();
        _libraryStore = libraryStore ?? new();
        _catalogTiming = catalogTiming ?? WorkspaceCatalogTiming.Default;
        _catalogTimer = new() { Interval = _catalogTiming.TickMilliseconds };
        _catalogTimer.Tick += async (_, _) => await CheckCatalogAsync();

        Icon = Branding.WindowIcon;
        Text = T("app.title");
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1240, 800);
        MinimumSize = new Size(700, 510);
        BackColor = Color.FromArgb(248, 249, 246);
        Font = new Font("Microsoft YaHei UI", 10f);
        _browser.DefaultBackgroundColor = BackColor;
        Controls.Add(_browser);
        Shown += async (_, _) => await InitializeWorkspaceAsync();
        FormClosing += OnClosing;
        Disposed += (_, _) =>
        {
            _startupTimer.Dispose();
            if (_closing)
                return;
            _closing = true;
            StopAgentConnectionMonitor();
            _catalogTimer.Dispose();
            _deepTimer.Dispose();
            _identity.Cancel();
            _deepRegistry.ForgetTemporary(_deepTemporaryScope);
            _identity.Dispose();
        };
    }

    private async Task InitializeWorkspaceAsync()
    {
        try
        {
            _startupTimer.Start();
            string directory = _workspaceDirectory;
            // Folder mapping can serve files before the request filter sees them. Serve only exact
            // manifest URLs, never resolve a request path against the filesystem.
            var files = await Task.Run(() => LoadWorkspaceResources(directory));
            if (_closing || _startupFailed) return;
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: _profileDirectory);
            if (_closing || _startupFailed)
                return;
            var controllerOptions = environment.CreateCoreWebView2ControllerOptions();
            controllerOptions.IsInPrivateModeEnabled = true;
            await _browser.EnsureCoreWebView2Async(environment, controllerOptions);
            if (_closing || _startupFailed)
                return;

            CoreWebView2 core = _browser.CoreWebView2;
            _browser.AllowExternalDrop = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.NavigationStarting += (_, e) => e.Cancel = e.Uri != WorkspaceUri;
            core.FrameNavigationStarting += (_, e) => e.Cancel = true;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.DownloadStarting += (_, e) => { e.Cancel = true; e.Handled = true; };
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (_, e) =>
            {
                e.Response = e.Request.Method == "GET" && files.TryGetValue(e.Request.Uri, out var file)
                    ? environment.CreateWebResourceResponse(new MemoryStream(file.Bytes, writable: false), 200, "OK", file.Headers)
                    : environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
            };
            core.NavigationCompleted += (_, e) =>
            {
                if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled && !_closing)
                {
                    _diagnosticLog?.Record(DiagnosticEvent.Workspace, DiagnosticState.Failed, reason: DiagnosticReason.PageLoadFailed);
                    ShowStartupError(L("app.pageLoadFailed"));
                }
            };
            core.WebMessageReceived += OnWebMessageReceived;
            core.Navigate(WorkspaceUri);
        }
        catch (WebView2RuntimeNotFoundException) when (!_closing)
        {
            _diagnosticLog?.Record(DiagnosticEvent.Workspace, DiagnosticState.Failed, reason: DiagnosticReason.RuntimeMissing);
            ShowStartupError(L("app.webviewMissing"), missingRuntime: true);
        }
        catch (Exception ex) when (!_closing)
        {
            _diagnosticLog?.Record(DiagnosticEvent.Workspace, DiagnosticState.Failed, reason: DiagnosticReason.InitializationFailed,
                error: DiagnosticLog.Classify(ex));
            ShowStartupError(L("app.startFailed"));
        }
        catch (Exception) when (_closing) { }
    }

    private void ShowStartupError(UiMessage text, bool missingRuntime = false)
    {
        _startupTimer.Stop();
        _startupFailed = true;
        _browser.Visible = false;
        if (Controls.OfType<FlowLayoutPanel>().Any())
            return;
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(30) };
        panel.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(580, 0), Text = UiStrings.Render(text, _preferences.Language) });
        if (missingRuntime)
        {
            var download = new Button { AutoSize = true, Text = T("app.microsoftDownload") };
            download.Click += (_, _) => TryOpen("https://developer.microsoft.com/microsoft-edge/webview2/#download");
            panel.Controls.Add(download);
        }
        Controls.Add(panel);
        panel.BringToFront();
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_closing || _startupFailed || e.Source != WorkspaceUri || _browser.CoreWebView2.Source != WorkspaceUri)
            return;
        long organizerRequestId = 0;
        long requestId = 0;
        string? action = null;
        bool ownsPicker = false;
        try
        {
            string message = e.WebMessageAsJson;
            if (message.Length > WorkspaceProtocol.MaxChars)
            {
                Send("toast", new { message = L("common.messageTooLarge") });
                return;
            }
            using var document = JsonDocument.Parse(message, new JsonDocumentOptions { MaxDepth = 8 });
            JsonElement data = document.RootElement;
            action = TextValue(data, "action");
            requestId = Number(data, "requestId");
            if (!WorkspaceProtocol.Accepts(action, data))
            {
                Send("toast", new { message = L("common.operationFailed") });
                return;
            }
            if (action == "ready" && !_pageReady)
            {
                _pageReady = true;
                Send("language", new { language = _preferences.Language, catalog = UiStrings.Catalog, protocol = WorkspaceProtocol.Description });
                return;
            }
            if (!_pageReady) return;
            if (!_rendered)
            {
                if (action != "rendered") return;
                _rendered = true;
                _startupTimer.Stop();
                _diagnosticLog?.Record(DiagnosticEvent.Workspace, DiagnosticState.Ready);
                PublishFirstRun();
                StartAgentConnectionMonitor();
                _catalogTimer.Start();
                _deepTimer.Start();
                await RefreshCoursesAsync(startup: true);
                return;
            }
            // Diagnostics do not count as interaction or affect the idle verification scheduler.
            if (action == "downloadAvailability")
            {
                if (_pageReady && !_closingAfterCatalogSave) RecordDownloadAvailability(data);
                return;
            }
            if (action == "exportLogs")
            {
                await Task.Yield();
                if (_pageReady && !_closing && !_closingAfterCatalogSave) await ExportDiagnosticLogsAsync();
                return;
            }
            if (action is "review" or "catalogOpen" or "deepCourseReview" or "firstRunLocations") organizerRequestId = Number(data, "organizerRequestId");
            if (action == "saveLanguage" && _pageReady && !_closingAfterCatalogSave)
            {
                await SaveLanguageAsync(data);
                return;
            }
            bool picker = action is "chooseLocation" or "libraryPickPath";
            if (_nativeDialogOpen || _closingAfterCatalogSave || (picker && _catalogPicker))
            {
                RejectReviewRequest(organizerRequestId);
                if (picker) Send("pickerClosed", new { requestId, message = L("common.waitForDialog") });
                if (action == "catalogOverrides") Send("categoryReceipt", new { requestId, saved = false, message = L("common.waitForDialog") });
                if (action == "saveWeekPreference") Send("weekPreferenceFinished", new { reviewId = Number(data, "reviewId") });
                if (action == "reviewPreview") Send("reviewPreviewFinished", new { requestId });
                if (action == "firstRunSaveAccount") Send("firstRunAccountSaved", new { saved = false, message = L("account.busy") });
                return;
            }
            if (picker)
            {
                if (requestId > 0 && Number(data, "expires") < DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                {
                    Send("pickerClosed", new { requestId, message = L("common.operationFailed") });
                    return;
                }
                _pickerRequestId = requestId;
                _catalogPicker = ownsPicker = true;
                Send("pickerAccepted", new { requestId });
            }
            if (action != "catalogOverrides")
                CatalogInteraction();
            if (action is "refresh" or "login" or "compare" or "selectCourse" or "directory" or "catalogOpen" or "firstRunLocations" or
                 "review" or "deepCourseReview" or "retryScan" or "preview" or "reviewPreview" or "chooseLocation" or
                "libraryPickPath" or "retryDownload" or "expandZip" || action == "catalogDrag" && Boolean(data, "held"))
                CancelLibraryContentCheck();
            if (action is "login" or "preview" or "reviewPreview" or "chooseLocation" or "libraryPickPath" or "expandZip" or "savePreviewApplication" or "deepImport")
            {
                // Native modal dialogs need their own message loop after the WebView callback returns.
                await Task.Yield();
                if (_closing || _closingAfterCatalogSave || _nativeDialogOpen)
                {
                    if (!_closing && picker) Send("toast", new { message = L("common.waitForDialog") });
                    if (!_closing && action == "reviewPreview")
                        Send("reviewPreviewFinished", new { requestId = Number(data, "requestId") });
                    if (!_closing && action == "savePreviewApplication")
                        PublishSettings(previewMessage: L("common.waitForDialog"));
                    return;
                }
            }
            await HandleActionAsync(action, data);
        }
        catch (Exception ex) when (ex is OperationCanceledException or JsonException or ArgumentException or IOException or
            UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException or Win32Exception)
        {
            if (action == "catalogOverrides") Send("categoryReceipt", new { requestId, saved = false, message = L("common.operationFailed") });
            else RejectReviewRequest(organizerRequestId, ex is OperationCanceledException ? null : L("common.operationFailed"));
        }
        finally
        {
            if (ownsPicker && _catalogPicker && _pickerRequestId == requestId) CloseCatalogPicker();
        }
    }

    private Task HandleActionAsync(string? action, JsonElement data) => action switch
    {
        "refresh" => RefreshCoursesAsync(),
        "login" => ManualLoginAsync(),
        "compare" => CompareAsync(),
        "settings" => ShowSettingsAsync(),
        "firstRunOpen" or "firstRunCollapse" or "firstRunSkip" or "firstRunFinish" or "firstRunNext" or
            "firstRunBack" or "firstRunSaveAccount" or "firstRunRetryLogin" or
            "firstRunLocations" => HandleFirstRunAsync(action, data),
        "agentCopyConfig" or "agentCopyForAi" => CopyAgentSetupAsync(action, data),
        "accountAdd" or "accountEdit" or "accountDelete" or "accountDefault" or "accountPause" => ChangeAccountAsync(action, data),
        "savePreferences" => SavePreferencesAsync(data),
        "savePreviewApplication" => SavePreviewApplicationAsync(data),
        "workspaceView" => SetWorkspaceViewAsync(data),
        "deepCourseReview" => OpenDeepCourseAsync(data),
        "deepList" or "deepDetail" or "deepMark" or "deepCreate" or "deepCopy" or "deepOpenDirectory" or
            "deepImport" or "deepCancel" or "deepApply" or "deepClose" or "deepHistory" or "deepArchive" or
            "deepRestore" => HandleDeepAsync(action, data),
        "libraryContentPreference" => SetLibraryContentPreferenceAsync(data),
        "selectCourse" => SelectCatalogCourseAsync(Number(data, "course")),
        "directory" => ShowDirectoryAsync(Number(data, "course")),
        "catalogDrag" => SetCatalogDragAsync(Boolean(data, "held")),
        "catalogOpen" => OpenCatalogNoticeAsync(Number(data, "course"), data),
        "catalogOverrides" => SaveCatalogOverridesAsync(data),
        "libraryAddCategory" => AddLibraryCategoryAsync(data),
        "libraryPickPath" => ChooseLibraryPathAsync(data),
        "libraryClearPath" => ClearLibraryPathAsync(data),
        "libraryRefresh" => RequestLibraryRefreshAsync(data),
        "saveWeekPreference" => SaveWeekPreferenceAsync(data),
        "openCourse" or "openActivity" => OpenMoodleAsync(Number(data, "course"), Number(data, "activity")),
        "preview" => PreviewAsync(Number(data, "course"), Number(data, "activity")),
        "reviewPreview" => PreviewReviewFileAsync(data),
        "reviewPreviewCancel" => CancelReviewPreviewAsync(Number(data, "requestId")),
        "expandZip" => ExpandZipAsync(data),
        "cancelZipExpansion" => CancelZipExpansionAsync(Number(data, "reviewId")),
        "dismissActivityNotice" => DismissActivityNoticeAsync(data),
        "review" => OpenReviewAsync(TextValue(data, "scope"), Number(data, "course"), data),
        "retryScan" when _review is { } review && review.Id == Number(data, "reviewId") => ScanAsync(review),
        "stopScan" => StopScanAsync(),
        "chooseLocation" => ConfirmReviewAsync(Number(data, "reviewId"), data),
        "retryDownload" => RetryDownloadAsync(),
        "cancelDownload" => CancelDownloadAsync(),
        "openDownloadLocation" => OpenDownloadLocationAsync(),
        _ => Task.CompletedTask
    };

    private void Send(string type, object? data = null)
    {
        if (!_pageReady || _closing || _browser.CoreWebView2 is not { Source: WorkspaceUri } core)
            return;
        System.Diagnostics.Debug.Assert(WorkspaceProtocol.Events.Contains(type, StringComparer.Ordinal));
        core.PostWebMessageAsJson(JsonSerializer.Serialize(new { version = WorkspaceProtocol.Version, type, data }, Json));
    }

    private string? PickDestination(string title, bool _)
    {
        using var picker = new FolderBrowserDialog
        {
            Description = title,
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        return picker.ShowDialog(this) == DialogResult.OK ? picker.SelectedPath : null;
    }

    private void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (_downloadCancellation is not null && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            _closeAfterDownload = true;
            _ = CancelDownloadAsync();
        }
        else if (e.CloseReason == CloseReason.UserClosing && (!_libraryWrite.IsCompleted || !_preferenceWrite.IsCompleted ||
            !_deepCommit.IsCompleted || _catalogSave is { IsCompleted: false }))
        {
            e.Cancel = true;
            if (!_closingAfterCatalogSave)
                _ = CloseAfterCatalogSaveAsync();
        }
    }

    private static bool TryOpen(string target)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException) { return false; }
    }

    private static string? TextValue(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;

    private static long Number(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number &&
        property.TryGetInt64(out long number) ? number : 0;

    private static bool Boolean(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.True;

    private static UiMessage ProbeMessage(ProbeStatus status) => status switch
    {
        ProbeStatus.AuthenticationRequired => L("session.moodleExpired"),
        ProbeStatus.PermissionDenied => L("session.permissionDenied"),
        ProbeStatus.NetworkError => L("session.networkError"),
        _ => L("session.unexpected")
    };
}

using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader;

internal sealed class LoginForm : Form
{
    private static readonly Uri CoursesUri = new(MoodleClient.Origin, "my/courses.php");
    private static readonly Uri AjaxUri = new(MoodleClient.Origin, "lib/ajax/service.php");

    private readonly WebView2 _browser = new();
    private readonly Label _originLabel = new();
    private readonly Label _statusLabel = new();
    private readonly Label _diagnosticsLabel = new();
    private readonly Button _verifyButton = new();
    private readonly Button _retryInitializationButton = new();

    private CancellationTokenSource? _verificationCancellation;
    private Uri? _currentTopLevelUri;
    private ulong _navigationId;
    private int _navigationEpoch;
    private int _pendingAutomaticVerificationEpoch = -1;
    private int _initializationAttempts;
    private bool _initializationStarted;
    private bool _initializing;
    private bool _coreReady;
    private bool _isNavigating;
    private bool _verificationInProgress;
    private bool _isClosing;

    internal int InitializationAttempts => _initializationAttempts;
    internal IReadOnlyList<MoodleCookie>? AcceptedCookies { get; private set; }
    internal MoodleProbeResult? AcceptedProbeResult { get; private set; }

    private readonly string _language;
    private string T(string key, params object?[] args) => UiStrings.Render(UiMessage.L(key, args), _language);

    internal LoginForm(string language = UiStrings.Chinese)
    {
        _language = language;
        Icon = Branding.WindowIcon;
        Text = T("login.title");
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(780, 560);
        Size = new Size(1040, 760);
        AutoScaleMode = AutoScaleMode.Font;
        Font = new Font("Microsoft YaHei UI", 10f);

        BuildLayout();
        Shown += OnShown;
        FormClosing += OnFormClosing;
    }

    private void BuildLayout()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(12),
            ColumnCount = 1,
            RowCount = 6
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var heading = MakeLabel(T("login.title"), 17f, FontStyle.Bold);
        heading.Margin = new Padding(0, 0, 0, 3);
        layout.Controls.Add(heading, 0, 0);

        var guidance = MakeLabel(T("login.guidance"), 9.5f);
        guidance.Margin = new Padding(0, 0, 0, 7);
        layout.Controls.Add(guidance, 0, 1);

        var actions = new FlowLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 5)
        };
        ConfigureButton(_verifyButton, T("login.verify"));
        _verifyButton.Enabled = false;
        _verifyButton.Click += OnVerifyClicked;
        ConfigureButton(_retryInitializationButton, T("login.retryInit"));
        _retryInitializationButton.Visible = false;
        _retryInitializationButton.Click += OnRetryInitializationClicked;
        actions.Controls.Add(_verifyButton);
        actions.Controls.Add(_retryInitializationButton);
        layout.Controls.Add(actions, 0, 2);

        _originLabel.Text = T("login.originDisconnected");
        _originLabel.Margin = new Padding(0, 2, 0, 3);
        layout.Controls.Add(_originLabel, 0, 3);

        var browserPanel = new Panel
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.FixedSingle,
            MinimumSize = new Size(500, 300),
            Margin = new Padding(0, 4, 0, 5)
        };
        _browser.Dock = DockStyle.Fill;
        browserPanel.Controls.Add(_browser);
        layout.Controls.Add(browserPanel, 0, 4);

        _statusLabel.Text = T("login.preparing");
        _statusLabel.AutoSize = true;
        _statusLabel.MaximumSize = new Size(950, 0);
        _statusLabel.Margin = new Padding(0, 2, 0, 4);
        layout.Controls.Add(_statusLabel, 0, 5);

        _diagnosticsLabel.Text = DiagnosticsText();
        _diagnosticsLabel.Dock = DockStyle.Bottom;
        _diagnosticsLabel.ForeColor = SystemColors.GrayText;
        _diagnosticsLabel.Padding = new Padding(12, 5, 12, 7);

        Controls.Add(layout);
        Controls.Add(_diagnosticsLabel);
    }

    private Label MakeLabel(string text, float size, FontStyle style = FontStyle.Regular) =>
        new()
        {
            AutoSize = true,
            MaximumSize = new Size(950, 0),
            Text = text,
            Font = new Font(Font.FontFamily, size, style),
            ForeColor = ForeColor
        };

    private static void ConfigureButton(Button button, string text)
    {
        button.AutoSize = true;
        button.MinimumSize = new Size(132, 36);
        button.Padding = new Padding(9, 3, 9, 3);
        button.Text = text;
        button.UseVisualStyleBackColor = true;
    }

    private async void OnShown(object? sender, EventArgs e)
    {
        if (_initializationStarted || _isClosing)
            return;

        _initializationStarted = true;
        await InitializeBrowserAsync();
    }

    private async void OnRetryInitializationClicked(object? sender, EventArgs e) =>
        await InitializeBrowserAsync();

    private async Task InitializeBrowserAsync()
    {
        if (_initializing || _isClosing || _coreReady)
            return;

        _initializing = true;
        _retryInitializationButton.Enabled = false;
        _statusLabel.Text = T("login.initializing");
        UpdateActionStates();

        try
        {
            if (_browser.CoreWebView2 is null)
            {
                string userDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "MoodleCourseDownloader",
                    "WebView2");
                _browser.CreationProperties = new CoreWebView2CreationProperties
                {
                    IsInPrivateModeEnabled = true,
                    UserDataFolder = userDataFolder
                };

                _initializationAttempts++;
                try
                {
                    await _browser.EnsureCoreWebView2Async();
                }
                finally
                {
                    if (!_isClosing && !_diagnosticsLabel.IsDisposed)
                        UpdateDiagnostics();
                }
            }

            if (_isClosing)
                return;

            CoreWebView2 core = _browser.CoreWebView2
                ?? throw new InvalidOperationException("WebView2 initialization did not create a core.");
            if (!core.Profile.IsInPrivateModeEnabled)
                throw new InvalidOperationException("WebView2 profile is not InPrivate.");

            CoreWebView2Settings settings = core.Settings;
            settings.IsPasswordAutosaveEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.IsWebMessageEnabled = false;

            core.NavigationStarting -= OnNavigationStarting;
            core.NavigationStarting += OnNavigationStarting;
            core.NavigationCompleted -= OnNavigationCompleted;
            core.NavigationCompleted += OnNavigationCompleted;
            core.NewWindowRequested -= OnNewWindowRequested;
            core.NewWindowRequested += OnNewWindowRequested;

            _coreReady = true;
            _retryInitializationButton.Visible = false;
            _statusLabel.Text = T("login.autoVerifyHelp");
            UpdateActionStates();
            core.Navigate(CoursesUri.AbsoluteUri);
        }
        catch (Exception)
        {
            if (!_isClosing)
            {
                _coreReady = false;
                _statusLabel.Text =
                    T("login.startFailed");
                _retryInitializationButton.Visible = true;
            }
        }
        finally
        {
            _initializing = false;
            if (!_isClosing && !IsDisposed)
                UpdateActionStates();
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (_isClosing)
            return;

        _navigationId = e.NavigationId;
        _navigationEpoch++;
        _pendingAutomaticVerificationEpoch = -1;
        _currentTopLevelUri = null;
        _isNavigating = true;
        _verificationCancellation?.Cancel();

        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out Uri? target) ||
            !string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            target.UserInfo.Length > 0)
        {
            e.Cancel = true;
            _isNavigating = false;
            _originLabel.Text = T("login.unsafeOrigin");
            _statusLabel.Text = T("login.httpsRequired");
            UpdateActionStates();
            return;
        }

        SetVisibleOrigin(target);
        _statusLabel.Text = IsMoodleOrigin(target)
            ? T("login.openingSchool")
            : T("login.followingRedirect");
        UpdateActionStates();
    }

    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_isClosing || e.NavigationId != _navigationId)
            return;

        _isNavigating = false;
        Uri? completedUri = e.IsSuccess ? ReadCurrentTopLevelUri() : null;
        _currentTopLevelUri = completedUri;
        if (completedUri is not null)
            SetVisibleOrigin(completedUri);

        if (!e.IsSuccess)
        {
            if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                _statusLabel.Text = T("login.loadFailed");
            UpdateActionStates();
            return;
        }

        if (completedUri is not null && IsMoodleCandidatePage(completedUri))
        {
            _statusLabel.Text = T("login.loadedVerifying");
            UpdateActionStates();
            await VerifyAsync(automatic: true, expectedNavigationEpoch: _navigationEpoch);
            return;
        }

        _statusLabel.Text = IsMoodleOrigin(completedUri)
            ? T("login.loadedHelp")
            : T("login.checkOrigin");
        UpdateActionStates();
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (!_isClosing && e.IsUserInitiated && sender is CoreWebView2 core &&
            Uri.TryCreate(e.Uri, UriKind.Absolute, out Uri? target) &&
            target.Scheme == Uri.UriSchemeHttps && target.UserInfo.Length == 0)
        {
            BeginInvoke(new Action(() =>
            {
                if (!_isClosing)
                    core.Navigate(target.AbsoluteUri);
            }));
        }
    }

    private Uri? ReadCurrentTopLevelUri()
    {
        string? source = _browser.CoreWebView2?.Source;
        return Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) ? uri : null;
    }

    private static bool IsMoodleOrigin(Uri? uri) =>
        uri is not null &&
        string.Equals(uri.Scheme, MoodleClient.Origin.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(uri.IdnHost, MoodleClient.Origin.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        uri.Port == MoodleClient.Origin.Port &&
        uri.UserInfo.Length == 0;

    private static bool IsMoodleCandidatePage(Uri? uri)
    {
        if (uri is null || !IsMoodleOrigin(uri))
            return false;

        string path = uri.AbsolutePath;
        return path == "/" || string.Equals(path, "/index.php", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(path, "/my", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("/my/", StringComparison.OrdinalIgnoreCase);
    }

    private void SetVisibleOrigin(Uri uri)
    {
        string origin = uri.IsDefaultPort
            ? $"{uri.Scheme}://{uri.IdnHost}"
            : $"{uri.Scheme}://{uri.IdnHost}:{uri.Port}";
        _originLabel.Text = T("login.origin", origin);
    }

    private void UpdateDiagnostics() =>
        _diagnosticsLabel.Text = DiagnosticsText();

    private string DiagnosticsText() =>
        T("login.diagnosticCounts", Environment.ProcessId, _initializationAttempts);

    private void UpdateActionStates()
    {
        _verifyButton.Enabled =
            _coreReady && !_initializing && !_isNavigating &&
            !_verificationInProgress && !_isClosing && IsMoodleOrigin(_currentTopLevelUri);
        if (_retryInitializationButton.Visible)
            _retryInitializationButton.Enabled = !_initializing && !_isClosing;
    }

    private async void OnVerifyClicked(object? sender, EventArgs e) =>
        await VerifyAsync(automatic: false, expectedNavigationEpoch: _navigationEpoch);

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_isClosing)
            return;

        _isClosing = true;
        _navigationEpoch++;
        _verificationCancellation?.Cancel();
        try
        {
            if (_browser.CoreWebView2 is { } core)
            {
                core.NavigationStarting -= OnNavigationStarting;
                core.NavigationCompleted -= OnNavigationCompleted;
                core.NewWindowRequested -= OnNewWindowRequested;
                core.Stop();
            }
        }
        catch (Exception)
        {
            // Closing must continue even if the embedded browser is already unavailable.
        }

        _browser.Dispose();
    }

    private async Task VerifyAsync(bool automatic, int expectedNavigationEpoch)
    {
        if (_isClosing || !_coreReady || _isNavigating || !IsMoodleOrigin(_currentTopLevelUri) ||
            expectedNavigationEpoch != _navigationEpoch)
            return;

        if (_verificationInProgress)
        {
            if (automatic &&
                expectedNavigationEpoch == _navigationEpoch &&
                IsMoodleCandidatePage(_currentTopLevelUri))
            {
                _pendingAutomaticVerificationEpoch = expectedNavigationEpoch;
            }
            return;
        }

        _verificationInProgress = true;
        var cancellation = new CancellationTokenSource();
        _verificationCancellation = cancellation;
        UpdateActionStates();
        _statusLabel.Text = T("login.verifying");

        bool runPendingAutomaticVerification = false;
        int pendingEpoch = -1;
        try
        {
            IReadOnlyList<MoodleCookie> cookies =
                await ReadMoodleCookiesAsync(expectedNavigationEpoch, cancellation.Token);
            if (!IsCurrentNavigation(expectedNavigationEpoch))
                return;

            if (cookies.Count == 0)
            {
                _statusLabel.Text =
                    T("login.invalidSession");
                return;
            }

            var client = new MoodleClient();
            MoodleProbeResult result = await client.ProbeAsync(cookies, cancellation.Token);
            if (!IsCurrentNavigation(expectedNavigationEpoch))
                return;

            if (result.Status is ProbeStatus.Success or ProbeStatus.NoCourses)
            {
                AcceptedCookies = result.UpdatedCookies is { Count: > 0 } updated &&
                                  updated.All(cookie => cookie.IsValid())
                    ? updated.ToArray()
                    : cookies;
                AcceptedProbeResult = result;
                _statusLabel.Text = T("login.verified");
                DialogResult = DialogResult.OK;
                Close();
                return;
            }

            _statusLabel.Text = result.Status switch
            {
                ProbeStatus.AuthenticationRequired =>
                    T("login.schoolRequiresSignIn"),
                ProbeStatus.PermissionDenied =>
                    T("login.permissionDenied"),
                ProbeStatus.NetworkError =>
                    T("login.networkError"),
                _ =>
                    UiStrings.Render(WorkspaceForm.ProbeFailure(result), _language)
            };
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentNavigation(expectedNavigationEpoch))
                _statusLabel.Text = T("login.verifyCancelled");
        }
        catch (Exception)
        {
            if (IsCurrentNavigation(expectedNavigationEpoch))
                _statusLabel.Text = T("login.verifyFailed");
        }
        finally
        {
            if (ReferenceEquals(_verificationCancellation, cancellation))
            {
                _verificationCancellation = null;
                _verificationInProgress = false;

                pendingEpoch = _pendingAutomaticVerificationEpoch;
                _pendingAutomaticVerificationEpoch = -1;
                runPendingAutomaticVerification =
                    pendingEpoch == _navigationEpoch &&
                    !_isClosing &&
                    !_isNavigating &&
                    IsMoodleCandidatePage(_currentTopLevelUri);

                if (!_isClosing && !IsDisposed)
                    UpdateActionStates();
            }

            cancellation.Dispose();
            if (runPendingAutomaticVerification && !IsDisposed && IsHandleCreated)
            {
                BeginInvoke(new Action(() =>
                    _ = VerifyAsync(automatic: true, expectedNavigationEpoch: pendingEpoch)));
            }
        }
    }

    private bool IsCurrentNavigation(int expectedNavigationEpoch) =>
        !_isClosing &&
        !IsDisposed &&
        !_isNavigating &&
        expectedNavigationEpoch == _navigationEpoch;

    private async Task<IReadOnlyList<MoodleCookie>> ReadMoodleCookiesAsync(
        int expectedNavigationEpoch,
        CancellationToken cancellationToken)
    {
        CoreWebView2 core = _browser.CoreWebView2
            ?? throw new InvalidOperationException("WebView2 is not initialized.");
        var selected = new Dictionary<(string Name, string Path), (MoodleCookie Cookie, int DomainPriority)>();

        foreach (Uri requestUri in new[] { CoursesUri, AjaxUri })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentNavigation(expectedNavigationEpoch))
                return Array.Empty<MoodleCookie>();

            var browserCookies = await core.CookieManager.GetCookiesAsync(requestUri.AbsoluteUri);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentNavigation(expectedNavigationEpoch))
                return Array.Empty<MoodleCookie>();

            foreach (CoreWebView2Cookie browserCookie in browserCookies)
            {
                if (!MoodleCookie.IsAllowedDomain(browserCookie.Domain) ||
                    !browserCookie.Name.StartsWith("MoodleSession", StringComparison.Ordinal) ||
                    !IsCookiePathApplicable(browserCookie.Path, requestUri.AbsolutePath))
                    continue;

                DateTimeOffset? expiresUtc = null;
                if (!browserCookie.IsSession)
                {
                    DateTimeOffset expiryUtc;
                    try
                    {
                        DateTime expiry = browserCookie.Expires;
                        expiryUtc = expiry.Kind switch
                        {
                            DateTimeKind.Utc => new DateTimeOffset(expiry),
                            DateTimeKind.Local => new DateTimeOffset(expiry).ToUniversalTime(),
                            _ => new DateTimeOffset(DateTime.SpecifyKind(expiry, DateTimeKind.Utc))
                        };
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                        continue;
                    }

                    if (expiryUtc <= DateTimeOffset.UtcNow)
                        continue;

                    expiresUtc = expiryUtc;
                }

                var cookie = new MoodleCookie(
                    browserCookie.Name,
                    browserCookie.Value,
                    browserCookie.Path,
                    expiresUtc,
                    browserCookie.IsHttpOnly);
                if (!cookie.IsValid())
                    continue;

                int domainPriority = IsExactMoodleHost(browserCookie.Domain) ? 2 : 1;
                var key = (cookie.Name, cookie.Path);
                if (!selected.TryGetValue(key, out var previous) ||
                    domainPriority > previous.DomainPriority)
                {
                    selected[key] = (cookie, domainPriority);
                }
            }
        }

        return selected.Values
            .Select(entry => entry.Cookie)
            .OrderBy(cookie => cookie.Name, StringComparer.Ordinal)
            .ThenBy(cookie => cookie.Path, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsExactMoodleHost(string? domain)
    {
        string normalizedDomain = domain?.TrimStart('.') ?? string.Empty;
        return string.Equals(
            normalizedDomain,
            MoodleClient.Origin.IdnHost,
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCookiePathApplicable(string? cookiePath, string requestPath)
    {
        if (string.IsNullOrEmpty(cookiePath) ||
            !cookiePath.StartsWith("/", StringComparison.Ordinal) ||
            !requestPath.StartsWith(cookiePath, StringComparison.Ordinal))
            return false;

        return requestPath.Length == cookiePath.Length ||
               cookiePath.EndsWith("/", StringComparison.Ordinal) ||
               requestPath[cookiePath.Length] == '/';
    }
}

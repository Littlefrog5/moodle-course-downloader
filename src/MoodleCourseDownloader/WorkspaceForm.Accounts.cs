using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed record WorkspaceManualLogin(IReadOnlyList<MoodleCookie> Cookies, MoodleProbeResult Probe);

internal sealed partial class WorkspaceForm
{
    private readonly Func<WorkspaceManualLogin?> _manualLogin;
    private CoursePreferences _preferences;
    private AccountLoadResult _accounts = new(SessionLoadStatus.Missing, [], null);
    private IReadOnlyList<MoodleCookie> _cookies = [];
    private bool _accountsRead;
    private bool _manualSession;
    private bool _refreshing;
    private bool _sessionReady;
    private bool _comparisonRunning;
    private int _loginInitializations;

    private async Task RefreshCoursesAsync(bool startup = false)
    {
        if (_refreshing || _downloadCancellation is not null || _review?.ScanCancellation is not null || _review?.ZipCancellation is not null)
            return;

        ReadAccounts();
        CancellationToken token = _identity.Token;
        bool revalidateVisible = !startup && _courseReviewCache is not null;
        _refreshing = true;
        var background = _catalogRead;
        background?.Cancel();
        PublishSession("loading", L("session.loadingCourses"));
        try
        {
            await RestoreCatalogAsync(token);
            if (!Current(token))
                return;
            SavedMoodleAccount? account = _manualSession ? null : _accounts.DefaultAccount;
            MoodleProbeResult result = _cookies.Count > 0
                ? await _client.ListCoursesAsync(_cookies, token)
                : new(ProbeStatus.AuthenticationRequired);
            if (!Current(token))
                return;

            _diagnosticLog?.RecordProbe(result);
            UiMessage? notice = null;
            if (account is not null && result.Status == ProbeStatus.AuthenticationRequired)
            {
                _cookies = [];
                _diagnosticLog?.Record(DiagnosticEvent.Session, DiagnosticState.SigningIn);
                PublishSession("loading", L("session.signInDefault"));
                (result, notice) = await SignInDefaultAsync(account, token);
                if (!Current(token))
                    return;
                _diagnosticLog?.RecordProbe(result);
            }

            if (!_manualSession && ReadAccounts())
            {
                PublishSession("signin", L("session.defaultChanged"));
                return;
            }

            _sessionReady = result.Status is ProbeStatus.Success or ProbeStatus.NoCourses;
            if (_sessionReady)
            {
                if (result.UpdatedCookies is { Count: > 0 and <= 8 } updated && updated.All(cookie => cookie.IsValid()))
                {
                    _cookies = updated.ToArray();
                    notice = SaveSession() ?? notice;
                }
                SetCourses(result.Courses, manualRefresh: revalidateVisible);
                if (revalidateVisible && _courses.ContainsKey(_selectedCourse) && _courseReviewCache is { } cache)
                {
                    // A cancelled background operation can still be winding down on the same key; the cache joins it safely.
                    long selected = _selectedCourse;
                    var prior = cache.FindDirectory(selected);
                    var directory = await cache.GetDirectoryAsync(selected, token, revalidate: true);
                    if (!Current(token))
                        return;
                    if (directory.Status == ProbeStatus.AuthenticationRequired)
                    {
                        RequireSession();
                        return;
                    }
                    if (directory.Status is ProbeStatus.Success or ProbeStatus.PermissionDenied)
                    {
                        CatalogDirectoryChecked(selected);
                        var after = cache.FindDirectory(selected);
                        if (!ReferenceEquals(prior, after))
                            AcceptCatalogDirectory(_courses[selected], prior, after);
                    }
                    else
                        _catalogDue[selected] = _catalogClock.Elapsed + _catalogTiming.Retry;
                }
                PublishSession(_courses.Count == 0 ? "empty" : "ready", notice);
                QueueCatalogSave();
            }
            else if (result.Status == ProbeStatus.AuthenticationRequired)
            {
                _cookies = [];
                PublishSession("signin", notice ?? AuthenticationHint());
            }
            else
            {
                PublishSession("unavailable", notice ?? (result.Status == ProbeStatus.UnexpectedResponse
                    ? ProbeFailure(result) : ProbeMessage(result.Status)));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _diagnosticLog?.Record(DiagnosticEvent.Session, DiagnosticState.Failed, error: DiagnosticLog.Classify(ex));
            if (Current(token))
            {
                _sessionReady = false;
                PublishSession("unavailable", L("session.loadFailed"));
            }
        }
        finally { _refreshing = false; }
    }

    private async Task<(MoodleProbeResult, UiMessage?)> SignInDefaultAsync(SavedMoodleAccount account, CancellationToken token)
    {
        string? password;
        try { password = _accountStore.ReadDefaultPassword(account); }
        catch (Exception ex) when (ex is InvalidOperationException or CryptographicException or DecoderFallbackException)
        {
            password = null;
        }
        if (password is null)
            return (new(ProbeStatus.AuthenticationRequired), L("session.defaultPasswordMissing"));

        var result = await _client.SignInAsync(account.Username, password, token);
        return result.Status switch
        {
            MoodleSignInStatus.ManualRequired => (new(ProbeStatus.AuthenticationRequired), L("session.autoLoginIncomplete")),
            MoodleSignInStatus.NetworkError => (new(ProbeStatus.NetworkError), L("session.autoLoginNetwork")),
            _ => (result.Courses ?? new(ProbeStatus.UnexpectedResponse), null)
        };
    }

    private bool ReadAccounts()
    {
        var fresh = _accountStore.Load();
        bool changed = !_accountsRead || _accounts.Status != fresh.Status || _accounts.DefaultAccount != fresh.DefaultAccount;
        _accounts = fresh;
        _accountsRead = true;
        if (changed)
        {
            ResetIdentity();
            _manualSession = false;
            _cookies = fresh.DefaultAccount is { } account ? _accountStore.ReadDefaultSession(account)
                : fresh.Status == SessionLoadStatus.Missing ? _sessionStore.Load().Cookies ?? [] : [];
        }
        return changed;
    }

    private void ResetIdentity()
    {
        _identity.Cancel();
        _identity.Dispose();
        _identity = new();
        ResetDeepIdentity();
        ResetCatalog();
        _sessionReady = false;
        _cookies = [];
        _courseReviewCache = null;
        _previewRequest = null;
        _courses.Clear();
        _review = null;
        _download = null;
        _downloadReviewId = null;
        _downloadResult = null;
        _downloadTitle = null;
        Send("reset", new { identityGeneration = _deepGeneration });
    }

    private UiMessage? SaveSession()
    {
        try
        {
            if (!_manualSession && _accounts.DefaultAccount is { } account && !_accountStore.SaveDefaultSession(account, _cookies))
                return L("session.defaultChangedBrief");
            if (_accounts.Status == SessionLoadStatus.Missing && _accountStore.Load().Status == SessionLoadStatus.Missing)
                _sessionStore.Save(_cookies);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException or ArgumentException)
        {
            return L("session.saveFailed");
        }
    }

    private async Task ManualLoginAsync()
    {
        if (_refreshing || _downloadCancellation is not null || _review?.ScanCancellation is not null || _review?.ZipCancellation is not null)
            return;

        WorkspaceManualLogin? accepted;
        _nativeDialogOpen = true;
        try { accepted = _manualLogin(); }
        finally { _nativeDialogOpen = false; }

        if (accepted is not { Cookies: { Count: > 0 } cookies, Probe: { Status: ProbeStatus.Success or ProbeStatus.NoCourses } result })
            return;

        _diagnosticLog?.RecordProbe(result);
        CancellationToken token = _identity.Token;
        if (_catalogSave is { IsCompleted: false } save)
            await save;
        if (!Current(token))
            return;

        ReadAccounts();
        ResetIdentity();
        _manualSession = true;
        _cookies = cookies.ToArray();
        UiMessage? notice = SaveSession();
        _sessionReady = true;
        SetCourses(result.Courses);
        PublishSession(_courses.Count == 0 ? "empty" : "ready", notice);
    }

    private WorkspaceManualLogin? ShowSchoolLogin()
    {
        using var login = new LoginForm(_preferences.Language);
        DialogResult decision = login.ShowDialog(this);
        _loginInitializations += login.InitializationAttempts;
        return decision == DialogResult.OK && login.AcceptedCookies is { } cookies && login.AcceptedProbeResult is { } result
            ? new(cookies, result) : null;
    }

    private async Task CompareAsync()
    {
        if (_comparisonRunning || !_sessionReady || _refreshing)
            return;
        _comparisonRunning = true;
        CancellationToken token = _identity.Token;
        Send("comparison", new { message = L("session.comparing") });
        try
        {
            var result = await _client.ProbeAnonymousAsync(token);
            if (Current(token))
                Send("comparison", new { message = result.Status == ProbeStatus.AuthenticationRequired
                    ? L("session.compareSuccess")
                    : L("session.compareInconclusive", ProbeMessage(result.Status)) });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { _comparisonRunning = false; }
    }

    private Task ShowSettingsAsync()
    {
        if (!_refreshing && _downloadCancellation is null && ReadAccounts())
            PublishSession("signin", L("session.defaultChanged"));
        PublishSettings();
        return Task.CompletedTask;
    }

    private async Task ChangeAccountAsync(string action, JsonElement data)
    {
        bool firstRun = action == "firstRunSaveAccount";
        void Failed(UiMessage message)
        {
            if (firstRun) Send("firstRunAccountSaved", new { saved = false, message });
            else PublishSettings(message);
        }
        if (_refreshing || _downloadCancellation is not null || _nativeDialogOpen ||
            firstRun && (_review?.ScanCancellation is not null || _review?.ZipCancellation is not null))
        {
            Failed(L("account.busy"));
            return;
        }

        if (ReadAccounts())
            PublishSession("signin", L("session.defaultChanged"));

        CancellationToken identity = _identity.Token;
        if (_catalogSave is { IsCompleted: false } save)
            await save;
        if (!Current(identity) || firstRun && !CanUseFirstRun(FirstRunStep.Account))
        {
            if (firstRun) Failed(L("account.changed"));
            return;
        }

        string? username = TextValue(data, "username");
        string? password = TextValue(data, "password");
        SavedMoodleAccount? expected = Guid.TryParse(TextValue(data, "id"), out Guid id) &&
            Guid.TryParse(TextValue(data, "revision"), out Guid revision)
            ? _accounts.Accounts.FirstOrDefault(account => account.Id == id && account.Revision == revision) : null;
        if ((action is "accountEdit" or "accountDelete" or "accountDefault") && expected is null)
        {
            PublishSettings(L("account.changed"));
            return;
        }
        bool editDefault = firstRun && !string.IsNullOrEmpty(TextValue(data, "id"));
        if (firstRun && (editDefault ? expected is null || expected != _accounts.DefaultAccount : _accounts.Accounts.Count != 0))
        {
            Failed(L("account.changed"));
            return;
        }

        try
        {
            switch (action)
            {
                case "firstRunSaveAccount": _accountStore.SaveSetupCredentials(expected, username ?? "", password ?? ""); break;
                case "accountAdd": _accountStore.Add(username ?? "", password ?? ""); break;
                case "accountEdit": _accountStore.Update(expected!, username ?? "", string.IsNullOrEmpty(password) ? null : password); break;
                case "accountDelete": _accountStore.Delete(expected!); break;
                case "accountDefault": _accountStore.SetDefault(expected); break;
                case "accountPause": _accountStore.SetDefault(null); break;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
        {
            Failed(UiMessage.FromException(ex) ?? L("account.saveFailed"));
            return;
        }

        bool changed = ReadAccounts();
        if (firstRun) Send("firstRunAccountSaved", new { saved = true });
        PublishSettings(L("account.saved"));
        if (changed || firstRun)
            await RefreshCoursesAsync();
    }

    // All four settings share a single file. Derive the next snapshot only after
    // the preceding save has published its result back on the window thread.
    private Task _preferenceWrite = Task.CompletedTask;
    private Task SavePreferenceChangeAsync(Func<CoursePreferences, CoursePreferences> change)
    {
        var previous = _preferenceWrite;
        async Task SaveAsync()
        {
            await previous.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            var updated = change(_preferences);
            if (updated == _preferences) return;
            await Task.Run(() => _preferencesStore.Save(updated));
            _preferences = updated;
        }
        return _preferenceWrite = SaveAsync();
    }

    private async Task SavePreferencesAsync(JsonElement data)
    {
        string? mode = TextValue(data, "mode");
        string? term = TextValue(data, "semester");
        CoursePreferences? preferences = mode switch
        {
            "Automatic" => new(),
            "All" => new(StartupCourseFilterMode.All),
            "FixedSemester" when AvailableTerms().Contains(term, StringComparer.Ordinal) => new(StartupCourseFilterMode.FixedSemester, term),
            _ => null
        };
        if (preferences is null)
        {
            PublishSettings(L("settings.invalidTerm"));
            return;
        }
        try
        {
            await SavePreferenceChangeAsync(current => current with { Mode = preferences.Mode, Semester = preferences.Semester });
            PublishSettings(L("settings.filterSaved"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            PublishSettings(L("settings.filterSaveFailed"));
        }
    }

    private void PublishSettings(UiMessage? message = null, UiMessage? previewMessage = null) => Send("settings", new
    {
        accounts = _accounts.Accounts.Select(account => new { account.Id, account.Revision, account.Username, isDefault = account == _accounts.DefaultAccount }),
        storage = _accounts.Status.ToString(),
        modes = _preferences.Mode.ToString(),
        semester = _preferences.Semester,
        checkLikelyExistingFiles = _preferences.CheckLikelyExistingFiles,
        agentAvailable = _agentSetup.Available,
        previewApplications = PreviewApplications(),
        terms = AvailableTerms().Append(_preferences.Semester).OfType<string>().Distinct().OrderDescending(),
        pid = Environment.ProcessId,
        loginInitializations = _loginInitializations,
        message, previewMessage
    });

    private void PublishSession(string status, UiMessage? message = null)
    {
        _diagnosticLog?.Record(DiagnosticEvent.Session, status switch
        {
            "loading" => DiagnosticState.Loading,
            "ready" => DiagnosticState.Ready,
            "empty" => DiagnosticState.Empty,
            "signin" => DiagnosticState.SignInRequired,
            _ => DiagnosticState.Unavailable
        }, courses: _sessionReady ? _courses.Count : null);
        Send("session", new
        {
            status, message, manual = _manualSession, defaultAccount = _accounts.DefaultAccount?.Username,
            hasSession = _sessionReady,
            savedProfile = _accounts.DefaultAccount is { } account ? new { account.Id, account.Revision, account.Username } : null,
            hasSavedAccounts = _accounts.Accounts.Count > 0
        });
    }

    private void RequireSession()
    {
        _diagnosticLog?.Record(DiagnosticEvent.Session, DiagnosticState.SignInRequired, reason: DiagnosticReason.SessionExpired);
        CancelLibraryContentCheck();
        _sessionReady = false;
        _cookies = [];
        _courseReviewCache?.UpdateCookies([]);
        _catalogRead?.Cancel();
        PublishSession("signin", L("session.expiredRefresh"));
    }

    private UiMessage AuthenticationHint() => _accounts.Status switch
    {
        SessionLoadStatus.Invalid or SessionLoadStatus.Unavailable => L("account.storeSignInHelp"),
        SessionLoadStatus.Loaded when _accounts.DefaultAccount is null => L("session.noDefaultAccount"),
        _ => L("session.signInHelp")
    };

    private bool Current(CancellationToken token) => !_closing && !token.IsCancellationRequested;
}

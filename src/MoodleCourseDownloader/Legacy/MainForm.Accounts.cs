using System.Security.Cryptography;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader;

public sealed partial class MainForm
{
    private readonly AccountStore _accountStore = new();
    private SavedMoodleAccount? _defaultAccount;
    private SessionLoadStatus _accountLoadStatus = SessionLoadStatus.Missing;
    private bool _usingManualSession;

    private async void OnSettingsClicked(object? sender, EventArgs e)
    {
        if (_operationInProgress || _isClosing)
            return;

        using (var settings = new SettingsForm(_preferences, AvailableSemesters(), _preferencesStore, _accountStore))
        {
            if (settings.ShowDialog(this) == DialogResult.OK)
                _preferences = settings.Preferences;
        }

        if (!_isClosing && AccountContextChanged(_accountStore.Load()))
            await CheckSavedSessionAsync(readDisk: true);
    }

    private async Task CheckSavedSessionAsync(bool readDisk)
    {
        if (_operationInProgress || _isClosing)
            return;

        AccountLoadResult accounts = _accountStore.Load();
        if (AccountContextChanged(accounts))
        {
            ResetAccountView();
            _accountLoadStatus = accounts.Status;
            _defaultAccount = accounts.DefaultAccount;
            readDisk = true;
        }

        if (readDisk && !_usingManualSession)
        {
            if (_defaultAccount is { } account)
            {
                _activeCookies = _accountStore.ReadDefaultSession(account);
                _sessionLoadStatus = _activeCookies.Count == 0 ? SessionLoadStatus.Missing : SessionLoadStatus.Loaded;
            }
            else if (accounts.Status == SessionLoadStatus.Missing)
            {
                // The old application saved a session without an account identity.
                SessionLoadResult legacy = _sessionStore.Load();
                _sessionLoadStatus = legacy.Status;
                _activeCookies = legacy.Cookies ?? [];
            }
        }

        if (_activeCookies.Count == 0 && (_defaultAccount is null || _usingManualSession))
        {
            RenderMainResult(new(ProbeStatus.AuthenticationRequired), saveNotice: null);
            return;
        }

        await RunCourseQueryAsync(comparison: false);
    }

    private bool AccountContextChanged(AccountLoadResult accounts) =>
        _accountLoadStatus != accounts.Status || _defaultAccount != accounts.DefaultAccount;

    private void ResetAccountView()
    {
        _usingManualSession = false;
        _activeCookies = [];
        _sessionLoadStatus = SessionLoadStatus.Missing;
        _selectedCourseId = null;
        _startupFilterApplied = false;
        ClearCourses(cancelDownload: true);
    }

    private async Task<(MoodleProbeResult Result, string? Notice)> SignInDefaultAsync(
        SavedMoodleAccount account, CancellationToken cancellationToken)
    {
        string? password;
        try { password = _accountStore.ReadDefaultPassword(account); }
        catch (Exception ex) when (ex is InvalidOperationException or CryptographicException or System.Text.DecoderFallbackException)
        {
            return (new(ProbeStatus.AuthenticationRequired), "无法读取默认账户的密码。请在“设置 → 账户”中更新密码，或手动登录。");
        }
        if (password is null)
            return (new(ProbeStatus.AuthenticationRequired), "默认账户不可用。请在“设置 → 账户”中检查。");

        MoodleSignInResult signIn = await _moodleClient.SignInAsync(account.Username, password, cancellationToken);
        return signIn.Status switch
        {
            MoodleSignInStatus.ManualRequired => (new(ProbeStatus.AuthenticationRequired),
                "自动登录未完成。请在“设置 → 账户”中核对凭据，或手动完成校方验证。"),
            MoodleSignInStatus.NetworkError => (new(ProbeStatus.NetworkError), "自动登录时无法连接 Moodle。"),
            _ => (signIn.Courses ?? new(ProbeStatus.UnexpectedResponse), null)
        };
    }

    private string? TrySaveCookies(IReadOnlyList<MoodleCookie> cookies)
    {
        try
        {
            if (!_usingManualSession && _defaultAccount is { } account)
            {
                if (!_accountStore.SaveDefaultSession(account, cookies))
                    return "默认账户已变更，暂未保存本次会话。";
            }
            else if (_accountLoadStatus == SessionLoadStatus.Missing && _accountStore.Load().Status == SessionLoadStatus.Missing)
            {
                _sessionStore.Save(cookies);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException or ArgumentException)
        {
            return "验证成功，但本机未能保存会话；关闭应用后可能需要重新登录。";
        }
    }
}

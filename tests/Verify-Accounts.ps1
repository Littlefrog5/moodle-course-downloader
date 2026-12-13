[CmdletBinding()]
param([string]$PublishDirectory = (Join-Path $PSScriptRoot '../artifacts/win-x64-accounts'))

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') { throw 'Run this test with pwsh -Sta.' }

Add-Type -AssemblyName System.Windows.Forms
foreach ($library in @('Microsoft.Web.WebView2.Core', 'Microsoft.Web.WebView2.WinForms',
        'MoodleCourseDownloader.Core', 'MoodleCourseDownloader')) {
    [void][Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath (Join-Path $PublishDirectory "$library.dll")).Path)
}
$privateInstance = [Reflection.BindingFlags]'Instance, NonPublic'
$formType = [MoodleCourseDownloader.MainForm]

Add-Type -TypeDefinition @'
#nullable enable
using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public sealed class MoodleAccountFixture
{
    public int Submissions;
    public int LegacyRequests;
    public bool Offline;
    public HttpMessageHandler CreateHandler(CookieContainer jar) => new Handler(this, jar);

    private sealed class Handler(MoodleAccountFixture fixture, CookieContainer jar) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.GetLeftPart(UriPartial.Authority) != "https://l.xmu.edu.my")
                throw new InvalidOperationException("Moodle origin mismatch in fixture.");
            if (fixture.Offline)
                return new(HttpStatusCode.ServiceUnavailable);

            string? session = jar.GetCookies(uri)["MoodleSession"]?.Value;
            if (uri.AbsolutePath == "/login/index.php")
            {
                if (request.Method == HttpMethod.Get)
                {
                    SetCookie(uri, "fresh-anonymous-fixture");
                    return Text("""
                        <html><body><form id="login" method="post" action="/login/index.php">
                        <input type="hidden" name="logintoken" value="fixture-token">
                        <input name="username"><input type="password" name="password">
                        <button type="submit">Log in</button></form></body></html>
                        """, "text/html");
                }

                Interlocked.Increment(ref fixture.Submissions);
                string body = await request.Content!.ReadAsStringAsync(token);
                if (session != "fresh-anonymous-fixture")
                    throw new InvalidOperationException("Fixture requests used the wrong cookie jar.");
                string? validSession = body switch
                {
                    "logintoken=fixture-token&username=fixture-first&password=fixture-pass-one" => "fixture-first-session",
                    "logintoken=fixture-token&username=fixture-second&password=fixture-pass-two" => "fixture-second-session",
                    "logintoken=fixture-token&username=fixture-second&password=fixture-updated" => "fixture-updated-session",
                    _ => null
                };
                if (validSession is null)
                    return Redirect("/login/index.php?loginredirect=1");
                SetCookie(uri, validSession);
                return Redirect("/my/");
            }

            int courseId = session switch
            {
                "fixture-first-session" => 701,
                "fixture-second-session" => 702,
                "fixture-updated-session" => 703,
                "fixture-legacy-session" => 704,
                _ => 0
            };
            if (uri.AbsolutePath == "/my/courses.php")
            {
                if (courseId == 704) Interlocked.Increment(ref fixture.LegacyRequests);
                return courseId == 0 ? Redirect("/login/index.php") :
                    Text("""<script>M.cfg = {"sesskey":"AbCdEf1234"};</script>""", "text/html");
            }
            if (uri.AbsolutePath == "/lib/ajax/service.php" && courseId != 0)
            {
                string data = await request.Content!.ReadAsStringAsync(token);
                return data.Contains("\"offset\":0", StringComparison.Ordinal)
                    ? Text("""[{"error":false,"data":{"nextoffset":1,"courses":[{"id":""" + courseId +
                        """, "fullname":"2026/09 Fixture course"}]}}]""", "application/json")
                    : Text("""[{"error":false,"data":{"nextoffset":1,"courses":[]}}]""", "application/json");
            }
            return new(HttpStatusCode.NotFound);
        }

        private void SetCookie(Uri address, string value) =>
            jar.Add(address, new Cookie("MoodleSession", value, "/") { Secure = true, HttpOnly = true });

        private static HttpResponseMessage Redirect(string path) => new(HttpStatusCode.SeeOther)
        {
            Headers = { Location = new Uri(path, UriKind.Relative) }
        };

        private static HttpResponseMessage Text(string data, string media) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(data, Encoding.UTF8, media)
        };
    }
}
'@

function Get-TestField($owner, [string]$name) {
    return ,($owner.GetType().GetField($name, $privateInstance).GetValue($owner))
}

function Assert-Equal($actual, $expected, [string]$label) {
    if ($actual -cne $expected) { throw "$label expected [$expected], got [$actual]." }
}

function Wait-ForUi([scriptblock]$condition, [string]$label) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (!(& $condition) -and $timer.Elapsed.TotalSeconds -lt 10) {
        [Windows.Forms.Application]::DoEvents()
        Start-Sleep -Milliseconds 15
    }
    if (!(& $condition)) { throw "Timed out: $label" }
}

function Show-FixtureWindow([Windows.Forms.Form]$form) {
    $form.ShowInTaskbar = $false
    $form.Opacity = 0
    $form.Show()
    [Windows.Forms.Application]::DoEvents()
}

function New-FixtureEditor($existing) {
    [Activator]::CreateInstance($formType.Assembly.GetType('MoodleCourseDownloader.AccountEditorForm'),
        $privateInstance, $null, @($vault, $existing), $null)
}

function Save-FromEditor($existing, [string]$username, [string]$password) {
    $editor = New-FixtureEditor $existing
    try {
        Show-FixtureWindow $editor
        $passInput = Get-TestField $editor '_password'
        Assert-Equal $passInput.UseSystemPasswordChar $true 'Password field is masked'
        Assert-Equal $passInput.TextLength 0 'Editor never loads the old password into the field'
        (Get-TestField $editor '_username').Text = $username
        $passInput.Text = $password
        $editor.AcceptButton.PerformClick()
        Assert-Equal $editor.DialogResult 'OK' 'Editor saved'
        $editor.GetType().GetProperty('SavedAccount', $privateInstance).GetValue($editor)
    } finally { $editor.Dispose() }
}

function New-FixtureMain {
    $main = $formType::new()
    $formType.GetField('_moodleClient', $privateInstance).SetValue($main, $client)
    $formType.GetField('_accountStore', $privateInstance).SetValue($main, $vault)
    $formType.GetField('_sessionStore', $privateInstance).SetValue($main, $legacy)
    $pane = Get-TestField $main '_courseContent'
    $pane.GetType().GetField('_client', $privateInstance).SetValue($pane, $client)
    Show-FixtureWindow $main
    Wait-ForUi { !(Get-TestField $main '_operationInProgress') } 'Initial Moodle request'
    return $main
}

function Assert-Course($main, [long]$id) {
    $grid = Get-TestField $main '_courseGrid'
    Assert-Equal $grid.Rows.Count 1 'Exactly one course is shown'
    Assert-Equal $grid.Rows[0].Cells[1].Value $id 'Course belongs to the active account'
    Assert-Equal (Get-TestField $main '_webViewInitializationAttempts') 0 'Automatic login skips embedded login window'
}

function Refresh-FixtureMain($main) {
    (Get-TestField $main '_retryButton').PerformClick()
    Wait-ForUi { !(Get-TestField $main '_operationInProgress') } 'Refresh Moodle request'
}

function Set-DefaultFromSettings($main, $profile) {
    $script:settingsFixtureError = $null
    $script:settingsAccountApplied = $false
    $script:settingsProfileId = $profile.Id
    $accountsTimer = [Windows.Forms.Timer]::new()
    $settingsTimer = [Windows.Forms.Timer]::new()
    $accountsTimer.Interval = 50
    $settingsTimer.Interval = 50

    $accountsTimer.add_Tick({
        param($timer, $args)
        $timer.Stop()
        $dialog = [Windows.Forms.Application]::OpenForms |
            Where-Object { $_.GetType().Name -eq 'AccountsForm' } | Select-Object -First 1
        try {
            if ($null -eq $dialog) { throw 'Account button did not open Moodle account settings.' }
            $list = Get-TestField $dialog '_accounts'
            foreach ($item in $list.Items) { $item.Selected = ($item.Tag.Id -eq $script:settingsProfileId) }
            (Get-TestField $dialog '_setDefault').PerformClick()
            $script:settingsAccountApplied = $true
        } catch { $script:settingsFixtureError = $_ }
        finally { if ($null -ne $dialog) { $dialog.Close() } }
    })

    $settingsTimer.add_Tick({
        param($timer, $args)
        $timer.Stop()
        $settings = [Windows.Forms.Application]::OpenForms |
            Where-Object { $_.GetType().Name -eq 'SettingsForm' } | Select-Object -First 1
        try {
            if ($null -eq $settings) { throw 'Main Settings button did not open the settings dialog.' }
            $accountsButton = $settings.Controls.Find('ManageAccounts', $true)[0]
            $accountsTimer.Start()
            $accountsButton.PerformClick()
        } catch { $script:settingsFixtureError = $_ }
        finally {
            $accountsTimer.Stop()
            if ($null -ne $settings) { $settings.DialogResult = [Windows.Forms.DialogResult]::Cancel }
        }
    })

    try {
        $settingsTimer.Start()
        (Get-TestField $main '_settingsButton').PerformClick()
        if ($null -ne $script:settingsFixtureError) { throw $script:settingsFixtureError }
        Assert-Equal $script:settingsAccountApplied $true 'Account settings were used'
        Wait-ForUi { !(Get-TestField $main '_operationInProgress') } 'Account change from settings'
    } finally {
        $settingsTimer.Dispose()
        $accountsTimer.Dispose()
    }
}

$testRoot = [IO.Path]::GetTempPath()
$testId = [Guid]::NewGuid().ToString('N')
$vaultPath = Join-Path $testRoot "moodle-account-test-$testId.dpapi"
$legacyPath = Join-Path $testRoot "moodle-account-test-$testId-legacy.dpapi"
$vault = [MoodleCourseDownloader.Core.AccountStore]::new($vaultPath)
$legacy = [MoodleCourseDownloader.Core.SessionStore]::new($legacyPath)
$fixture = [MoodleAccountFixture]::new()
$factory = [Delegate]::CreateDelegate([Func[Net.CookieContainer, Net.Http.HttpMessageHandler]], $fixture,
    [MoodleAccountFixture].GetMethod('CreateHandler'))
$client = [MoodleCourseDownloader.Core.MoodleClient]::new($factory)
$main = $null
try {
    $first = Save-FromEditor $null 'fixture-first' 'fixture-pass-one'
    $second = Save-FromEditor $null 'fixture-second' 'fixture-pass-two'
    Assert-Equal $vault.Load().DefaultAccount.Id $first.Id 'First saved account is the default'
    $legacy.Save([MoodleCourseDownloader.Core.MoodleCookie[]]@(
        [MoodleCourseDownloader.Core.MoodleCookie]::new('MoodleSession', 'fixture-legacy-session', '/', $null, $true)))
    Write-Output 'PASS masked account editor saves multiple accounts and sets the first as default'

    $main = New-FixtureMain
    Assert-Course $main 701
    Assert-Equal $fixture.Submissions 1 'Missing account session submits once'
    $main.Dispose()
    $main = New-FixtureMain
    Assert-Course $main 701
    Assert-Equal $fixture.Submissions 1 'Opening again reuses the saved session'
    Assert-Equal $fixture.LegacyRequests 0 'An unrelated legacy session was never opened'
    Write-Output 'PASS normal startup signs in once and a reopened window reuses its account session'

    $expired = [MoodleCourseDownloader.Core.MoodleCookie]::new('MoodleSession', 'fixture-expired-session', '/', $null, $true)
    $main.Dispose()
    [void]$vault.SaveDefaultSession($first, [MoodleCourseDownloader.Core.MoodleCookie[]]@($expired))
    $main = New-FixtureMain
    Assert-Course $main 701
    Assert-Equal $fixture.Submissions 2 'Expired session triggers just one login'
    Write-Output 'PASS expiry sign-in restores the default account and refreshes the course list'

    Set-DefaultFromSettings $main $second
    Assert-Equal $vault.Load().DefaultAccount.Id $second.Id 'Account list applies the new default'
    Assert-Course $main 702
    Assert-Equal $fixture.Submissions 3 'Switching default does not reuse the previous account session'
    $second = Save-FromEditor $second 'fixture-second' 'fixture-updated'
    Refresh-FixtureMain $main
    Assert-Course $main 703
    Assert-Equal $fixture.Submissions 4 'Editing a password invalidates only its session'
    Write-Output 'PASS selecting a default and changing its password replace the visible course list'

    $fixture.Offline = $true
    Refresh-FixtureMain $main
    Assert-Equal (Get-TestField $main '_statusLabel').Text '网络暂不可用' 'Network error has a retry state'
    Assert-Equal $fixture.Submissions 4 'Network failure does not resubmit a password'
    $fixture.Offline = $false
    Refresh-FixtureMain $main
    Assert-Course $main 703
    Assert-Equal $fixture.Submissions 4 'Restored network keeps the existing session'
    Write-Output 'PASS network failure preserves the session for retry'

    $second = Save-FromEditor $second 'fixture-second' 'invalid-fixture-pass'
    Refresh-FixtureMain $main
    Assert-Equal (Get-TestField $main '_statusLabel').Text '需要登录' 'Invalid credentials prompt a manual fallback'
    Assert-Equal (Get-TestField $main '_loginButton').Enabled $true 'Manual login is available'
    Assert-Equal $fixture.Submissions 5 'Invalid credentials are submitted only once'
    Assert-Equal $vault.ReadDefaultSession($second).Count 0 'Rejected login stores no session'
    $vault.Delete($second)
    $main.Dispose()
    $main = New-FixtureMain
    Assert-Equal (Get-TestField $main '_courseGrid').Rows.Count 0 'Deleting the default leaves the course list empty'
    Assert-Equal $vault.Load().Accounts.Count 1 'Deleting one account preserves the other'
    Assert-Equal $fixture.LegacyRequests 0 'Deleting the default does not revive the legacy session'
    Assert-Equal $fixture.Submissions 5 'No saved default makes no credential submission'
    Write-Output 'PASS failed login keeps manual login available; deletion disables automatic login without reviving an old account'

    Write-Output '6/6 account WinForms scenarios passed.'
} finally {
    if ($null -ne $main) { $main.Dispose() }
    [IO.File]::Delete($vaultPath)
    [IO.File]::Delete($legacyPath)
}

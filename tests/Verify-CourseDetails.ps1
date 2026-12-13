[CmdletBinding()]
param(
    [string]$PublishDirectory = (Join-Path $PSScriptRoot '../artifacts/win-x64-course-details'),
    [switch]$VerifyXmum
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') {
    throw 'Run this test with pwsh -Sta.'
}

Add-Type -AssemblyName System.Windows.Forms
foreach ($library in @('Microsoft.Web.WebView2.Core', 'Microsoft.Web.WebView2.WinForms',
        'MoodleCourseDownloader.Core', 'MoodleCourseDownloader')) {
    [void][Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath (Join-Path $PublishDirectory "$library.dll")).Path)
}
$privateInstance = [Reflection.BindingFlags]'Instance, NonPublic'
$formType = [MoodleCourseDownloader.MainForm]
$resultType = [MoodleCourseDownloader.Core.MoodleProbeResult]
$absentAccountVault = Join-Path ([IO.Path]::GetTempPath()) ("moodle-course-details-no-accounts-$([Guid]::NewGuid().ToString('N')).dpapi")

function Get-TestField($owner, [string]$name) {
    return ,($owner.GetType().GetField($name, $privateInstance).GetValue($owner))
}

function Assert-Equal($actual, $expected, [string]$label) {
    if ($actual -cne $expected) { throw "$label expected [$expected], got [$actual]." }
}

function Wait-ForUi([scriptblock]$condition, [string]$label, [int]$seconds = 30) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (!(& $condition) -and $timer.Elapsed.TotalSeconds -lt $seconds) {
        [Windows.Forms.Application]::DoEvents()
        Start-Sleep -Milliseconds 20
    }
    if (!(& $condition)) { throw "Timed out: $label" }
}

function New-TestForm([MoodleCourseDownloader.Core.CoursePreferences]$preferences, $client, $sessionStore) {
    $form = $formType::new()
    $formType.GetField('_preferences', $privateInstance).SetValue($form, $preferences)
    $formType.GetField('_accountStore', $privateInstance).SetValue($form, [MoodleCourseDownloader.Core.AccountStore]::new($absentAccountVault))
    if ($client) {
        $formType.GetField('_moodleClient', $privateInstance).SetValue($form, $client)
        $contentPane = Get-TestField $form '_courseContent'
        $contentPane.GetType().GetField('_client', $privateInstance).SetValue($contentPane, $client)
        $formType.GetField('_sessionStore', $privateInstance).SetValue($form, $sessionStore)
    }
    $startup = $formType.GetMethod('OnFirstShown', $privateInstance).CreateDelegate([EventHandler], $form)
    $form.remove_Shown($startup)
    $form.ShowInTaskbar = $false
    $form.Opacity = 0
    $form.Show()
    [Windows.Forms.Application]::DoEvents()
    return $form
}

function Show-Result($form, $result) {
    [void]$formType.GetMethod('RenderMainResult', $privateInstance).Invoke($form, @($result, $null))
    [Windows.Forms.Application]::DoEvents()
}

function New-TestPdf {
    $pdf = [Text.StringBuilder]::new("%PDF-1.4`n")
    $body = 'BT /F1 24 Tf 35 120 Td (Course preview) Tj ET'
    $pdfObjects = @(
        '<< /Type /Catalog /Pages 2 0 R >>',
        '<< /Type /Pages /Kids [3 0 R] /Count 1 >>',
        '<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 210] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>',
        '<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>',
        "<< /Length $($body.Length) >>`nstream`n$body`nendstream"
    )
    $offsets = [Collections.Generic.List[int]]::new()
    for ($i = 0; $i -lt $pdfObjects.Count; $i++) {
        $offsets.Add($pdf.Length)
        [void]$pdf.Append("$($i + 1) 0 obj`n$($pdfObjects[$i])`nendobj`n")
    }
    $xref = $pdf.Length
    [void]$pdf.Append("xref`n0 6`n0000000000 65535 f `n")
    foreach ($offset in $offsets) { [void]$pdf.Append(('{0:D10} 00000 n ' -f $offset) + "`n") }
    [void]$pdf.Append("trailer`n<< /Size 6 /Root 1 0 R >>`nstartxref`n$xref`n%%EOF`n")
    return ,([Text.Encoding]::ASCII.GetBytes($pdf.ToString()))
}

function Test-LocalPreview($hostControl, [byte[]]$bytes, [string]$extension) {
    $previewType = $formType.Assembly.GetType('MoodleCourseDownloader.CourseFilePreview', $true)
    $preview = [Activator]::CreateInstance($previewType, $true)
    $preview.Dock = 'Fill'
    $hostControl.Controls.Add($preview)
    $preview.BringToFront()
    $path = $null
    try {
        $show = $previewType.GetMethod('ShowFileAsync', $privateInstance).Invoke($preview,
            @($bytes, $extension, [Threading.CancellationToken]::None))
        Wait-ForUi { $show.IsCompleted } "offline $extension preview"
        [void]$show.GetAwaiter().GetResult()
        $browser = Get-TestField $preview '_browser'
        Assert-Equal $browser.Source.IsFile $true 'Preview is local'
        Assert-Equal $browser.CoreWebView2.Profile.IsInPrivateModeEnabled $true 'Preview is InPrivate'
        $path = $browser.Source.LocalPath
        Assert-Equal ([IO.Path]::GetExtension($path)) $extension 'Preview uses the expected viewer'
        if ($preview.ClientSize.Width -lt 150 -or $preview.ClientSize.Height -lt 100) {
            throw "Preview has insufficient space: $($preview.ClientSize)."
        }
    } finally {
        $preview.Dispose()
    }
    Wait-ForUi { ![IO.File]::Exists($path) } "offline $extension temporary copy" 10
}

function Test-PreviewAndReturn($pane, $item) {
    $tree = Get-TestField $pane '_directory'
    $notice = Get-TestField $pane '_notice'
    $tree.SelectedNode = $item
    $item.EnsureVisible()
    $previousTop = $tree.TopNode
    $previewField = $pane.GetType().GetField('_preview', $privateInstance)
    $requestField = $pane.GetType().GetField('_request', $privateInstance)
    $click = [Windows.Forms.TreeNodeMouseClickEventArgs]::new($item, 'Left', 1, $item.Bounds.X, $item.Bounds.Y)
    [void]$tree.GetType().GetMethod('OnNodeMouseClick', $privateInstance).Invoke($tree, @($click))
    Wait-ForUi { !$requestField.GetValue($pane) } "PDF navigation ($($notice.Text))" 55
    $preview = $previewField.GetValue($pane)
    if (!$preview) { throw "PDF did not open: $($notice.Text)" }
    $browser = Get-TestField $preview '_browser'
    Assert-Equal $browser.Source.IsFile $true 'Preview is local'
    Assert-Equal $browser.CoreWebView2.Profile.IsInPrivateModeEnabled $true 'Preview browser is isolated'
    Assert-Equal ([IO.Path]::GetExtension($browser.Source.LocalPath)) '.pdf' 'Selected file opens in the PDF viewer'
    Assert-Equal (Get-TestField $pane '_download').Enabled $true 'Download is available'
    $path = $browser.Source.LocalPath
    (Get-TestField $pane '_back').PerformClick()
    Assert-Equal $tree.Visible $true 'Back restores the directory'
    Assert-Equal $tree.TopNode $previousTop 'Back restores the scroll position'
    Assert-Equal $tree.SelectedNode $item 'Back restores the resource selection'
    Wait-ForUi { ![IO.File]::Exists($path) } 'Temporary PDF is cleaned up' 10
}

# The fixed preference is round-tripped using a temporary path, rather than altering the user's preference file.
$tempPreferences = Join-Path ([IO.Path]::GetTempPath()) ("moodle-preference-test-$([Guid]::NewGuid().ToString('N')).json")
$store = [MoodleCourseDownloader.Core.CoursePreferencesStore]::new($tempPreferences)
$store.Save([MoodleCourseDownloader.Core.CoursePreferences]::new('FixedSemester', '2025/09'))
$form = New-TestForm ($store.Load())
try {
    $fixture = $resultType::new('Success', $null, $null)
    $resultType.GetProperty('Courses').SetValue($fixture, [MoodleCourseDownloader.Core.CourseSample[]]@(
        [MoodleCourseDownloader.Core.CourseSample]::new(9, '2026/09 Course A'),
        [MoodleCourseDownloader.Core.CourseSample]::new(10, '2025/09 Course B')
    ))
    Show-Result $form $fixture
    $grid = Get-TestField $form '_courseGrid'
    $pane = Get-TestField $form '_courseContent'
    $heading = Get-TestField $pane '_heading'
    $settings = Get-TestField $form '_settingsButton'
    Assert-Equal (Get-TestField $form '_yearFilter').SelectedItem '2025' 'Opening year'
    Assert-Equal (Get-TestField $form '_semesterFilter').SelectedItem '2025/09' 'Opening semester'
    Assert-Equal $grid.SelectedRows[0].Cells[1].Value 10 'Automatically selected course'
    Assert-Equal $heading.Text '2025/09 Course B' 'Matching detail heading'
    if (!$settings.Visible -or $settings.Left -lt ($settings.Parent.Width / 2)) {
        throw 'Settings is missing from the right side of the main header.'
    }
    Write-Output 'PASS saved default opens its year, semester and first course, with Settings at the top right'

    $hostControl = Get-TestField $pane '_content'
    Test-LocalPreview $hostControl (New-TestPdf) '.pdf'
    $png = [Convert]::FromBase64String('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLttAAAAABJRU5ErkJggg==')
    Test-LocalPreview $hostControl $png '.png'
    Write-Output 'PASS PDF and PNG open in an isolated WebView2 and their temporary copies are cleaned up'
} finally {
    $form.Dispose()
    [IO.File]::Delete($tempPreferences)
}

Add-Type -TypeDefinition @"
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

public sealed class CourseDetailsFixture(byte[] pdf)
{
    private const string CourseList = """
        [{"error":false,"data":{"nextoffset":5,"courses":[
            {"id":13601,"fullname":"2026/09 Course A"},
            {"id":13901,"fullname":"2026/09 Slow course"},
            {"id":13848,"fullname":"CST210 OOP-JAVA 2026/09"},
            {"id":11308,"fullname":"Malay 09/2025"},
            {"id":11218,"fullname":"Orientation"}
        ]}}]
        """;

    private int _slowRequestStarted;
    private int _slowRequestCanceled;
    private int _fileRequests;

    public bool SlowRequestStarted => Volatile.Read(ref _slowRequestStarted) != 0;
    public bool SlowRequestCanceled => Volatile.Read(ref _slowRequestCanceled) != 0;
    public int FileRequests => Volatile.Read(ref _fileRequests);
    public HttpMessageHandler CreateHandler(CookieContainer _) => new Handler(this);

    private sealed class Handler(CourseDetailsFixture fixture) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/my/courses.php")
                return Text("""<script>M.cfg = {"sesskey":"AbCdEf1234"};</script>""", "text/html");
            if (uri.AbsolutePath == "/mod/resource/view.php")
            {
                Interlocked.Increment(ref fixture._fileRequests);
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/pluginfile.php/fixture/lecture.pdf", UriKind.Relative);
                return redirect;
            }
            if (uri.AbsolutePath == "/pluginfile.php/fixture/lecture.pdf")
            {
                var content = new ByteArrayContent(fixture.GetPdf());
                content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            if (uri.AbsolutePath != "/lib/ajax/service.php")
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            using var requestJson = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var call = requestJson.RootElement[0];
            var args = call.GetProperty("args");
            if (call.GetProperty("methodname").GetString() == "core_course_get_enrolled_courses_by_timeline_classification")
            {
                return args.GetProperty("offset").GetInt32() == 0
                    ? Text(CourseList, "application/json")
                    : Text("""[{"error":false,"data":{"nextoffset":5,"courses":[]}}]""", "application/json");
            }
            if (call.GetProperty("methodname").GetString() != "core_courseformat_get_state")
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            int id = args.GetProperty("courseid").GetInt32();
            if (id == 13901)
            {
                Volatile.Write(ref fixture._slowRequestStarted, 1);
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { if (token.IsCancellationRequested) Volatile.Write(ref fixture._slowRequestCanceled, 1); }
            }

            int[] sectionIds = Enumerable.Range(1, id == 13848 ? 16 : 1).ToArray();
            var state = new
            {
                course = new { id, sectionlist = sectionIds },
                section = sectionIds.Select(i => new { id = i, title = $"Week {i}", visible = true, cmlist = new[] { 5000 + i } }),
                cm = sectionIds.Select(i => new { id = 5000 + i, name = $"Lecture {i}", module = "resource", uservisible = true, url = $"/mod/resource/view.php?id={5000 + i}" })
            };
            return Text(JsonSerializer.Serialize(new[] { new { error = false, data = JsonSerializer.Serialize(state) } }), "application/json");
        }

        private static HttpResponseMessage Text(string text, string type) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(text, Encoding.UTF8, type)
        };
    }

    private byte[] GetPdf() => pdf;
}
"@
$transport = [CourseDetailsFixture]::new((New-TestPdf))
$factory = [Delegate]::CreateDelegate(
    [Func[Net.CookieContainer, Net.Http.HttpMessageHandler]],
    $transport,
    [CourseDetailsFixture].GetMethod('CreateHandler')
)
$mockClient = [MoodleCourseDownloader.Core.MoodleClient]::new($factory)
$sessionPath = "$tempPreferences.dpapi"
$mockStore = [MoodleCourseDownloader.Core.SessionStore]::new($sessionPath)
$mockStore.Save([MoodleCourseDownloader.Core.MoodleCookie[]]@(
    [MoodleCourseDownloader.Core.MoodleCookie]::new('MoodleSession', 'fixture-session', '/', $null, $true)
))
$automatic = [MoodleCourseDownloader.Core.CoursePreferences]::new()
$form = $null
try {
    $form = New-TestForm $automatic $mockClient $mockStore
    $startup = $formType.GetMethod('CheckSavedSessionAsync', $privateInstance).Invoke($form, @($true))
    Wait-ForUi { $startup.IsCompleted } 'offline saved session and course list'
    [void]$startup.GetAwaiter().GetResult()

    $grid = Get-TestField $form '_courseGrid'
    $term = Get-TestField $form '_semesterFilter'
    $pane = Get-TestField $form '_courseContent'
    $tree = Get-TestField $pane '_directory'
    $expected = $automatic.ResolveStartupSemester([DateOnly]::FromDateTime([DateTime]::Today), [string[]]@('2026/09', '2025/09'))
    Assert-Equal $term.SelectedItem ($expected ?? '全部') 'Offline startup semester'
    Assert-Equal $grid.SelectedRows[0].Index 0 'Offline startup selects the first visible course'
    Assert-Equal (Get-TestField $form '_webViewInitializationAttempts') 0 'Offline login WebView2 initialization count'
    Wait-ForUi { $tree.Visible } 'offline initial directory'
    Assert-Equal $transport.FileRequests 0 'Opening the directory does not request files'
    Write-Output "PASS mock saved session opens $($term.SelectedItem) and the first course directory with no file requests or login WebView2"

    (Get-TestField $form '_yearFilter').SelectedItem = '全部'
    $term.SelectedItem = '全部'
    $slow = @($grid.Rows | Where-Object { $_.Cells[1].Value -eq 13901 })[0]
    $course = @($grid.Rows | Where-Object { $_.Cells[1].Value -eq 13848 })[0]
    $grid.CurrentCell = $slow.Cells[0]
    Wait-ForUi { $transport.SlowRequestStarted } 'mock slow course request'
    $grid.CurrentCell = $course.Cells[0]
    Wait-ForUi { $transport.SlowRequestCanceled -and $tree.Visible } 'mock slow request canceled and CST210 shown'
    Assert-Equal (Get-TestField $pane '_courseId') 13848 'Fast switching ends on CST210'
    Assert-Equal $tree.Nodes.Count 16 'CST210 sections after rapid switching'
    Assert-Equal $transport.FileRequests 0 'Switching courses does not request files'
    Write-Output 'PASS mock fast switching cancels the old request and displays only the selected course directory'

    $resource = $tree.Nodes[13].Nodes[0]
    $resource.EnsureVisible()
    if ($tree.TopNode -eq $tree.Nodes[0]) { throw 'Fixture did not scroll the directory.' }
    Test-PreviewAndReturn $pane $resource
    Assert-Equal $transport.FileRequests 1 'Click requested exactly one file'
    Write-Output 'PASS mock PDF click enables download, returns to the same selection and scroll position, and removes the temporary file'
} finally {
    if ($form) { $form.Dispose() }
    [IO.File]::Delete($sessionPath)
}

if (!$VerifyXmum) { return }

$session = [MoodleCourseDownloader.Core.SessionStore]::new().Load()
Assert-Equal $session.Status 'Loaded' 'Saved session'
$client = [MoodleCourseDownloader.Core.MoodleClient]::new()
$result = $client.ListCoursesAsync($session.Cookies).GetAwaiter().GetResult()
Assert-Equal $result.Status 'Success' 'Moodle course list'
$automatic = [MoodleCourseDownloader.Core.CoursePreferences]::new()
$terms = [string[]]@($result.Courses | ForEach-Object {
    $classification = [MoodleCourseDownloader.Core.CourseSemester]::Classify($_)
    if ($classification.Item1) { $classification.Item1 }
})
$expected = $automatic.ResolveStartupSemester([DateOnly]::FromDateTime([DateTime]::Today), $terms)
$form = New-TestForm $automatic
try {
    $formType.GetField('_activeCookies', $privateInstance).SetValue($form, $session.Cookies)
    Show-Result $form $result
    $term = Get-TestField $form '_semesterFilter'
    $grid = Get-TestField $form '_courseGrid'
    $pane = Get-TestField $form '_courseContent'
    $tree = Get-TestField $pane '_directory'
    $notice = Get-TestField $pane '_notice'
    $previewField = $pane.GetType().GetField('_preview', $privateInstance)
    Assert-Equal $term.SelectedItem ($expected ?? '全部') 'System date selects the opening semester'
    Assert-Equal (Get-TestField $form '_webViewInitializationAttempts') 0 'Login WebView2 initialization count'
    Assert-Equal $previewField.GetValue($pane) $null 'Preview starts only on click'
    Assert-Equal $grid.SelectedRows[0].Index 0 'Automatically selected first course'
    Wait-ForUi { $tree.Visible } "initial course directory ($($notice.Text))"
    $firstId = $grid.SelectedRows[0].Cells[1].Value
    Write-Output "PASS XMUM startup selects $($term.SelectedItem), $($grid.Rows.Count)/$($result.Courses.Count) courses, first course $firstId and $($tree.Nodes.Count) sections; WebView2 login initialization 0"

    $year = Get-TestField $form '_yearFilter'
    $year.SelectedItem = '全部'
    $term.SelectedItem = '全部'
    $cst210 = @($grid.Rows | Where-Object { $_.Cells[1].Value -eq 13848 })[0]
    $other = @($grid.Rows | Where-Object { $_.Cells[1].Value -notin @(13848, $firstId) })[0]
    $grid.CurrentCell = $other.Cells[0]
    $grid.CurrentCell = $cst210.Cells[0]
    Wait-ForUi { $tree.Visible } "CST210 directory ($($notice.Text))"
    Assert-Equal (Get-TestField $pane '_courseId') 13848 'Fast switching ends on CST210'
    $resources = @($tree.Nodes | ForEach-Object { $_.Nodes } | Where-Object { $_.Tag.IsFile })
    if ($tree.Nodes.Count -eq 0 -or $resources.Count -eq 0) { throw 'CST210 directory has no sections or file resources.' }
    Write-Output "PASS rapid switching ends on CST210 with $($tree.Nodes.Count) sections and $($resources.Count) files"

    Test-PreviewAndReturn $pane $resources[0]
    Write-Output 'PASS real CST210 PDF opens, offers download and restores the directory and scroll position on return'
} finally {
    $form.Dispose()
}

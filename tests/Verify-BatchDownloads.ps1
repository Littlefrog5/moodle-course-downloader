[CmdletBinding()]
param(
    [string]$PublishDirectory = (Join-Path $PSScriptRoot '../artifacts/win-x64-organize-selection'),
    [string]$CapturePath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') { throw 'Run this test with pwsh -Sta.' }

Add-Type -AssemblyName System.Windows.Forms
[Windows.Forms.Application]::EnableVisualStyles()
foreach ($library in @('Microsoft.Web.WebView2.Core', 'Microsoft.Web.WebView2.WinForms',
        'MoodleCourseDownloader.Core', 'MoodleCourseDownloader')) {
    [void][Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath (Join-Path $PublishDirectory "$library.dll")).Path)
}

Add-Type -TypeDefinition @'
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

public sealed class MoodleBatchWindowFixture
{
    public ConcurrentQueue<int> Requests { get; } = new();
    public string Folder { get; set; }
    public string CurrentSemester { get; }
    public string EarlierSemester { get; }
    public int PickCount { get; private set; }
    public int Mode;
    public int SlowStarted;
    public int SlowCancelled;

    public MoodleBatchWindowFixture(string currentSemester, string earlierSemester)
    {
        CurrentSemester = currentSemester;
        EarlierSemester = earlierSemester;
    }

    public string PickDirectory(string title)
    {
        PickCount++;
        return Folder;
    }

    public HttpMessageHandler CreateHandler(CookieContainer _) => new Handler(this);

    public static void ClickButton(SynchronizationContext uiContext, Action click)
    {
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(uiContext);
            click();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
    private static extern nint SendMessage(nint handle, uint message, nint wParam, nint lParam);

    public static void Click(nint handle, int x, int y)
    {
        nint position = (y << 16) | (x & 0xFFFF);
        SendMessage(handle, 0x0201, 1, position);
        SendMessage(handle, 0x0202, 0, position);
    }

    public static void PressSpace(nint handle)
    {
        SendMessage(handle, 0x0100, 0x20, 0x00390001);
        SendMessage(handle, 0x0101, 0x20, unchecked((int)0xC0390001));
    }

    private sealed class Handler(MoodleBatchWindowFixture fixture) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Uri uri = request.RequestUri!;
            if (uri.AbsolutePath == "/my/courses.php")
                return Text("""<script>M.cfg = {"sesskey":"AbCdEf1234"};</script>""", "text/html");
            if (uri.AbsolutePath == "/lib/ajax/service.php")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                int course = body.RootElement[0].GetProperty("args").GetProperty("courseid").GetInt32();
                return course switch
                {
                    101 => DirectoryPage(101, [11, 12, 13, 14]),
                    102 => DirectoryPage(102, [21]),
                    103 => DirectoryPage(103, [31]),
                    104 => DirectoryPage(104, [14]),
                    _ => new(HttpStatusCode.NotFound)
                };
            }
            int mode = Volatile.Read(ref fixture.Mode);
            if (uri.AbsolutePath == "/mod/folder/view.php" && uri.Query == "?id=13")
                return mode == 4 ? new(HttpStatusCode.ServiceUnavailable) : Text("""
                    <div class="foldertree"><div id="folder_tree0">
                       <a href="/pluginfile.php/80/mod_folder/content/0/Lab%207.pdf">Lab file</a>
                       <a href="/pluginfile.php/80/mod_folder/content/0/Week%208.zip">ZIP file</a>
                    </div></div>
                    """, "text/html");

            int file = uri.AbsolutePath switch
            {
                "/mod/resource/view.php" => int.Parse(uri.Query.Substring(4).Split('&')[0], System.Globalization.CultureInfo.InvariantCulture),
                "/pluginfile.php/80/mod_folder/content/0/Lab%207.pdf" => 131,
                "/pluginfile.php/80/mod_folder/content/0/Week%208.zip" => 132,
                _ => 0
            };
            if (file == 0) return new(HttpStatusCode.NotFound);
            bool transfer = request.Method == HttpMethod.Get;
            if (transfer) fixture.Requests.Enqueue(file);
            if (transfer && file == 12 && mode == 1)
                return new(HttpStatusCode.Forbidden);
            if (transfer && file == 12 && mode == 2)
            {
                Volatile.Write(ref fixture.SlowStarted, 1);
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { if (token.IsCancellationRequested) Volatile.Write(ref fixture.SlowCancelled, 1); }
            }
            if (transfer && file == 12 && mode == 3)
                return new(HttpStatusCode.SeeOther) { Headers = { Location = new Uri("/login/index.php", UriKind.Relative) } };

            var content = new ByteArrayContent(Encoding.UTF8.GetBytes($"original-{file}"));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
                { FileNameStar = file switch { 21 => "Lab-21.pdf", 131 => "Lab 7.pdf", 132 => "Week 8.zip", _ => $"Handout-{file}.pdf" } };
            return new(HttpStatusCode.OK) { Content = content };
        }

        private static HttpResponseMessage DirectoryPage(int course, int[] files)
        {
            var state = new
            {
                course = new { id = course, sectionlist = new[] { 1 } },
                section = new[] { new { id = 1, title = "Week 1", cmlist = files, visible = true } },
                cm = files.Select(file => new
                {
                    id = file,
                    name = file switch
                    {
                        11 => "课程讲义（长文件名布局检查）" + new string('A', 100),
                        13 => "实验资料",
                        14 => "作业活动",
                        _ => $"课件 {file}"
                    },
                    module = file == 13 ? "folder" : file == 14 ? "assign" : "resource",
                    uservisible = true,
                    url = $"/mod/{(file == 13 ? "folder" : file == 14 ? "assign" : "resource")}/view.php?id={file}"
                })
            };
            return Text(JsonSerializer.Serialize(new[] { new { error = false, data = state } }), "application/json");
        }

        private static HttpResponseMessage Text(string text, string type) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(text, Encoding.UTF8, type)
        };
    }
}
'@

$flags = [Reflection.BindingFlags]'Instance, NonPublic'
$formType = [MoodleCourseDownloader.MainForm]
$resultType = [MoodleCourseDownloader.Core.MoodleProbeResult]
$current = [MoodleCourseDownloader.Core.CoursePreferences]::GetAutomaticSemester([DateOnly]::FromDateTime([DateTime]::Today))
$earlier = ('{0:0000}/09' -f ([int]$current.Substring(0, 4) - 1))
$tempRoot = [IO.Directory]::CreateTempSubdirectory('moodle-batch-ui-')
$fixture = [MoodleBatchWindowFixture]::new($current, $earlier)

function Field($owner, [string]$name) {
    return ,($owner.GetType().GetField($name, $flags).GetValue($owner))
}

function Assert-Equal($actual, $expected, [string]$label) {
    if ($actual -cne $expected) { throw "$label expected [$expected], got [$actual]." }
}

function Wait-ForUi([scriptblock]$condition, [string]$label) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (!(& $condition) -and $timer.Elapsed.TotalSeconds -lt 15) {
        [Windows.Forms.Application]::DoEvents()
        Start-Sleep -Milliseconds 15
    }
    if (!(& $condition)) { throw "Timed out: $label" }
}

function Show-OfflineCourses($form) {
    $data = $resultType::new('Success', $null, $null)
    $resultType.GetProperty('Courses').SetValue($data, [MoodleCourseDownloader.Core.CourseSample[]]@(
        [MoodleCourseDownloader.Core.CourseSample]::new(101, "$current Algorithms"),
        [MoodleCourseDownloader.Core.CourseSample]::new(102, "$current Systems"),
        [MoodleCourseDownloader.Core.CourseSample]::new(103, "$earlier History"),
        [MoodleCourseDownloader.Core.CourseSample]::new(104, 'Orientation')
    ))
    [void]$formType.GetMethod('RenderMainResult', $flags).Invoke($form, @($data, $null))
}

function New-FixtureWindow {
    $picker = [Delegate]::CreateDelegate([Func[string, string]], $fixture, [MoodleBatchWindowFixture].GetMethod('PickDirectory'))
    $form = $formType.GetConstructor($flags, $null, [Type[]]@([Func[string, string]]), $null).Invoke(@($picker))
    $factory = [Delegate]::CreateDelegate([Func[Net.CookieContainer, Net.Http.HttpMessageHandler]],
        $fixture, [MoodleBatchWindowFixture].GetMethod('CreateHandler'))
    $client = [MoodleCourseDownloader.Core.MoodleClient]::new($factory)
    $pane = Field $form '_courseContent'
    $formType.GetField('_moodleClient', $flags).SetValue($form, $client)
    $pane.GetType().GetField('_client', $flags).SetValue($pane, $client)
    $formType.GetField('_sessionStore', $flags).SetValue($form, [MoodleCourseDownloader.Core.SessionStore]::new((Join-Path $tempRoot.FullName 'session.dpapi')))
    $formType.GetField('_accountStore', $flags).SetValue($form, [MoodleCourseDownloader.Core.AccountStore]::new((Join-Path $tempRoot.FullName 'accounts.dpapi')))
    $formType.GetField('_preferences', $flags).SetValue($form, [MoodleCourseDownloader.Core.CoursePreferences]::new('FixedSemester', $earlier))
    $formType.GetField('_activeCookies', $flags).SetValue($form, [MoodleCourseDownloader.Core.MoodleCookie[]]@(
        [MoodleCourseDownloader.Core.MoodleCookie]::new('MoodleSession', 'batch-offline-session', '/', $null, $true)
    ))

    $startup = $formType.GetMethod('OnFirstShown', $flags).CreateDelegate([EventHandler], $form)
    $form.remove_Shown($startup)
    $form.ShowInTaskbar = $false
    $form.Opacity = 0
    $form.Show()
    Show-OfflineCourses $form
    [Windows.Forms.Application]::DoEvents()
    return $form
}

function Get-CheckboxPoint($tree, [Windows.Forms.TreeNode]$node) {
    $bounds = $node.Bounds
    $y = $bounds.Top + [int]($tree.ItemHeight / 2)
    for ($x = [Math]::Max(0, $bounds.Left - 40); $x -lt $bounds.Left; $x++) {
        $hit = $tree.HitTest($x, $y)
        if ($hit.Node -eq $node -and $hit.Location.HasFlag([Windows.Forms.TreeViewHitTestLocations]::StateImage)) {
            return [Drawing.Point]::new($x, $y)
        }
    }
    return $null
}

function Send-TreeKey($tree, [Windows.Forms.Keys]$key) {
    [void][Windows.Forms.TreeView].GetMethod('OnKeyDown', $flags).Invoke($tree, @([Windows.Forms.KeyEventArgs]::new($key)))
}

function Click-Button([Windows.Forms.Button]$button) {
    # PowerShell can restore its own context outside the WinForms event dispatch.
    $click = [Windows.Forms.Button].GetMethod('PerformClick').CreateDelegate([Action], $button)
    [MoodleBatchWindowFixture]::ClickButton($uiContext, $click)
}

function Review-Control([Windows.Forms.Form]$dialog, [string]$name) {
    $controls = $dialog.Controls.Find($name, $true)
    Assert-Equal $controls.Count 1 "Review control $name"
    return $controls[0]
}

function Review-Row([Windows.Forms.DataGridView]$grid, [string]$fileName) {
    $row = $grid.Rows | Where-Object { $_.Cells['FileName'].Value -ceq $fileName } | Select-Object -First 1
    if (!$row) { throw "File $fileName is missing from the download review." }
    return $row
}

function Click-ReviewCell([Windows.Forms.DataGridView]$grid, [string]$fileName, [string]$column) {
    $row = Review-Row $grid $fileName
    $bounds = $grid.GetCellDisplayRectangle($grid.Columns[$column].Index, $row.Index, $true)
    if ($bounds.Width -lt 2 -or $bounds.Height -lt 2) { throw "File $fileName or column $column is outside the visible grid." }
    [MoodleBatchWindowFixture]::Click($grid.Handle, $bounds.X + [int]($bounds.Width / 2), $bounds.Y + [int]($bounds.Height / 2))
}

function Start-Download([Windows.Forms.Button]$button, [scriptblock]$edit) {
    $result = [pscustomobject]@{ Seen = $false; Error = $null }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $timer = [Windows.Forms.Timer]::new()
    $timer.Interval = 30
    $timer.Add_Tick({
        $dialog = [Windows.Forms.Application]::OpenForms |
            Where-Object Name -eq 'BatchDownloadReview' | Select-Object -First 1
        if ($dialog -and (Field $dialog '_confirm').Enabled) {
            $timer.Stop()
            try {
                Check-Requests ''
                Assert-Equal (Test-Path -LiteralPath $fixture.Folder) $false 'The preview has not created download files'
                $result.Seen = $true
                if ($edit) { & $edit $dialog }
                if ($dialog.DialogResult -eq [Windows.Forms.DialogResult]::None) {
                    Click-Button (Field $dialog '_confirm')
                }
            } catch {
                $result.Error = $_
                $dialog.DialogResult = [Windows.Forms.DialogResult]::Cancel
            }
        } elseif ($watch.Elapsed.TotalSeconds -ge 8) {
            $timer.Stop()
            if ($dialog) { $dialog.Close() }
            $result.Error = 'The download review did not finish loading.'
        }
    }.GetNewClosure())
    try {
        $timer.Start()
        Click-Button $button
        if ($result.Error) { throw $result.Error }
        Assert-Equal $result.Seen $true 'Entry point opens the download review'
    } finally { $timer.Dispose() }
}

function Save-WindowImage([Windows.Forms.Form]$window, [string]$path) {
    $image = [Drawing.Bitmap]::new($window.Width, $window.Height)
    try {
        $window.DrawToBitmap($image, [Drawing.Rectangle]::new(0, 0, $image.Width, $image.Height))
        $image.Save($path, [Drawing.Imaging.ImageFormat]::Png)
    } finally { $image.Dispose() }
}

function Start-Case([string]$name, [int]$mode = 0) {
    $fixture.Folder = Join-Path $tempRoot.FullName $name
    $fixture.Mode = $mode
    $fixture.SlowStarted = 0
    $fixture.SlowCancelled = 0
    $fixture.Requests.Clear()
}

function Wait-Batch([string]$label) {
    Wait-ForUi { $null -ne (Field $form '_batchResult') -and $null -eq (Field $form '_batchCancellation') } $label
    return (Field $form '_batchResult')
}

function Check-Requests([string]$expected) {
    Assert-Equal ($fixture.Requests.ToArray() -join ',') $expected 'Moodle file requests'
}

function Check-PartialCleanup([string]$directory) {
    if (@(Get-ChildItem -LiteralPath $directory -Filter '.moodle-*' -Recurse -Force).Count) {
        throw "Batch staging files remain under $directory."
    }
}

function Read-BatchDetails([Windows.Forms.Button]$button) {
    $captured = [pscustomobject]@{ Text = $null }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $timer = [Windows.Forms.Timer]::new()
    $timer.Interval = 30
    $timer.Add_Tick({
        $dialog = [Windows.Forms.Application]::OpenForms |
            Where-Object Text -eq '批量下载详情' | Select-Object -First 1
        if ($dialog) {
            $text = $dialog.Controls | Where-Object { $_ -is [Windows.Forms.TextBox] } | Select-Object -First 1
            if ($text) { $captured.Text = $text.Text }
            $dialog.DialogResult = [Windows.Forms.DialogResult]::OK
        } elseif ($watch.Elapsed.TotalSeconds -ge 3) {
            $unexpected = [Windows.Forms.Application]::OpenForms |
                Where-Object { $_.Modal -and $_.Owner -eq $form } | Select-Object -First 1
            if ($unexpected) { $unexpected.Close() }
        }
    }.GetNewClosure())
    try {
        $timer.Start()
        Click-Button $button
        return $captured.Text
    } finally { $timer.Dispose() }
}

$form = $null
$uiContext = $null
try {
    $form = New-FixtureWindow
    $uiContext = [Windows.Forms.WindowsFormsSynchronizationContext]::new()
    $grid = Field $form '_courseGrid'
    $year = Field $form '_yearFilter'
    $term = Field $form '_semesterFilter'
    $pane = Field $form '_courseContent'
    $tree = Field $pane '_directory'
    $selected = Field $pane '_downloadSelection'
    $whole = Field $pane '_downloadCourse'
    $archive = Field $form '_archiveSemester'
    $cancel = Field $form '_batchCancel'
    $retry = Field $form '_batchRetry'
    $details = Field $form '_batchDetails'
    $status = Field $form '_batchStatus'
    $downloadLocation = Field $form '_batchOpen'
    $batchMessage = Field $form '_batchMessage'
    $batchProgress = Field $form '_batchProgress'
    $form.Size = $form.MinimumSize
    [Windows.Forms.Application]::DoEvents()

    # The saved startup preference and current course filter deliberately point at a different semester.
    Assert-Equal $term.SelectedItem $earlier 'Fixture opens the old semester'
    Assert-Equal $grid.SelectedRows[0].Cells[1].Value 103 'Only History is in the startup grid'
    Assert-Equal $archive.Text "归档本学期 $current（2 门）" 'Archive button states the date-based scope'
    if (!$archive.Visible -or !$archive.Enabled -or $archive.Right -gt $archive.Parent.ClientSize.Width) {
        throw 'Semester archive is unavailable or clipped at minimum window size.'
    }
    Start-Case 'semester'
    Start-Download $archive {
        param($dialog)
        $files = Field $dialog '_grid'
        Assert-Equal $files.Rows.Count 5 'Semester preview contains folder members'
        $filter = Field $dialog '_filter'
        $organize = Review-Control $dialog 'ToggleDownloadOrganizer'
        $tutorial = Review-Control $dialog 'MoveDownloadToTutorial'
        $organizeCount = Review-Control $dialog 'OrganizeSelectionCount'
        $feedback = Review-Control $dialog 'DownloadOrganizationFeedback'
        $undo = Review-Control $dialog 'UndoDownloadCategory'
        Assert-Equal $tutorial.Visible $false 'Folder actions are hidden while choosing downloads'
        Assert-Equal $files.Columns['Download'].Visible $true 'Download checkboxes are shown initially'
        Click-Button $organize
        Assert-Equal $files.Columns['Download'].Visible $false 'Organizer hides only the download checkboxes'
        Assert-Equal $files.Columns['Organize'].Visible $true 'Organizer has its own check indicators'
        Assert-Equal (Field $dialog '_confirm').Enabled $true 'An empty organizer selection does not block downloads'
        Assert-Equal $tutorial.Enabled $false 'A destination requires at least one selection'

        Click-ReviewCell $files 'Handout-12.pdf' 'FileName'
        Click-ReviewCell $files 'Lab 7.pdf' 'Source'
        Assert-Equal ((Review-Row $files 'Handout-12.pdf').Cells['Organize'].Value) $true 'Second tap preserves the first selection'
        Assert-Equal ((Review-Row $files 'Lab 7.pdf').Cells['Organize'].Value) $true 'Clicking a source cell selects the whole row'
        Assert-Equal (Field $dialog '_confirm').Enabled $false 'Apply or clear an unfinished selection before downloading'
        if ($organizeCount.Text -notmatch '已选 2 份') { throw "Organizer should show two selected files, got [$($organizeCount.Text)]." }
        $filter.SelectedItem = [MoodleCourseDownloader.Core.CourseMaterialCategory]::Lab
        Assert-Equal $files.Rows.Count 3 'Lab filter includes the folder and the other course'
        if ($organizeCount.Text -notmatch '已选 1 份') { throw 'The filter must drop hidden selections and preserve visible ones.' }
        Click-ReviewCell $files 'Week 8.zip' 'Organize'
        Assert-Equal ((Review-Row $files 'Week 8.zip').Cells['Organize'].Value) $true 'Clicking the check indicator toggles exactly once'
        Click-ReviewCell $files 'Week 8.zip' 'FileName'
        Assert-Equal ((Review-Row $files 'Week 8.zip').Cells['Organize'].Value) $false 'Second click clears only that file'
        [MoodleBatchWindowFixture]::PressSpace($files.Handle)
        Assert-Equal ((Review-Row $files 'Week 8.zip').Cells['Organize'].Value) $true 'Space selects the focused filename'
        $files.CurrentCell = (Review-Row $files 'Week 8.zip').Cells['Organize']
        [MoodleBatchWindowFixture]::PressSpace($files.Handle)
        Assert-Equal ((Review-Row $files 'Week 8.zip').Cells['Organize'].Value) $false 'Space clears the focused check indicator exactly once'

        Click-Button (Review-Control $dialog 'SelectVisibleForCategory')
        if ($organizeCount.Text -notmatch '已选 3 份') { throw 'Select all should select the current list.' }
        Click-Button (Review-Control $dialog 'ClearCategorySelection')
        Assert-Equal $tutorial.Enabled $false 'Clear all disables the destination buttons'
        Click-ReviewCell $files 'Lab 7.pdf' 'FileName'
        Click-ReviewCell $files 'Week 8.zip' 'Category'
        if ($CapturePath) { Save-WindowImage $dialog $CapturePath }
        $dialog.Size = $dialog.MinimumSize
        [Windows.Forms.Application]::DoEvents()
        foreach ($name in @('Assignment', 'Lecture', 'Tutorial', 'Lab', 'Others')) {
            $destination = Review-Control $dialog "MoveDownloadTo$name"
            if (!$destination.Visible -or $destination.Right -gt $destination.Parent.ClientSize.Width -or
                $destination.Left + $destination.Parent.Left + $destination.Width -gt $files.Parent.ClientSize.Width) {
                throw "Folder action $name is clipped at minimum window size."
            }
        }
        $oldEvidence = (Review-Row $files 'Lab 7.pdf').Cells['Evidence'].Value
        Click-Button $tutorial
        Assert-Equal $files.Rows.Count 1 'Moved files leave the Lab filter'
        if ($feedback.Text -notmatch '2 份.*Tutorial') { throw "Missing feedback for the move: [$($feedback.Text)]." }
        Assert-Equal $tutorial.Enabled $false 'Moving clears the organizer selection'
        Assert-Equal (Field $dialog '_confirm').Enabled $true 'Downloading is immediately available after the move'
        Assert-Equal $undo.Enabled $true 'The last move can be undone'
        $filter.SelectedIndex = 0
        $movedFiles = 'Lab 7.pdf', 'Week 8.zip'
        foreach ($name in $movedFiles) {
            $row = Review-Row $files $name
            Assert-Equal $row.Cells['Category'].Value 'Tutorial' 'Both edited rows changed category'
            Assert-Equal $row.Cells['Evidence'].Value '手动归类' 'The new classification has a visible source'
        }
        Assert-Equal ((Review-Row $files 'Handout-12.pdf').Cells['Category'].Value) 'Others' 'A hidden selection was not moved'
        Click-Button $undo
        foreach ($name in $movedFiles) {
            Assert-Equal ((Review-Row $files $name).Cells['Category'].Value) 'Lab' 'Undo restores both previous folders'
        }
        Assert-Equal ((Review-Row $files 'Lab 7.pdf').Cells['Evidence'].Value) $oldEvidence 'Undo restores the automatic evidence'

        foreach ($destination in @($tutorial, (Review-Control $dialog 'MoveDownloadToAssignment'))) {
            foreach ($name in $movedFiles) { Click-ReviewCell $files $name 'FileName' }
            Click-Button $destination
        }
        Click-Button $undo
        foreach ($name in $movedFiles) {
            $row = Review-Row $files $name
            Assert-Equal $row.Cells['Category'].Value 'Tutorial' 'Undo restores the previous manual category'
            Assert-Equal $row.Cells['Evidence'].Value '手动归类' 'Undo restores the previous manual evidence'
        }
        Assert-Equal $undo.Visible $false 'Only the last move is undoable'
        Click-Button $organize
        Assert-Equal $files.Columns['Download'].Visible $true 'Finishing restores the download checkboxes'
        Assert-Equal $files.Columns['Organize'].Visible $false 'Finishing hides the organizer indicators'
        foreach ($row in $files.Rows) {
            if (!$row.Cells['Download'].Value) {
                throw 'Organizing changed the initial download selection.'
            }
        }
        Check-Requests ''
        Click-Button $organize
        Assert-Equal (Field $dialog '_confirm').Enabled $true 'The semester ZIP can be started directly from the organizer'
    }
    $archived = Wait-Batch 'semester archive'
    Check-Requests '11,12,131,132,21'
    Assert-Equal $fixture.PickCount 1 'One folder picker for a semester'
    Assert-Equal $archived.SavedCount 5 'All supported files in the semester'
    Assert-Equal $archived.SkippedActivities 1 'The assignment activity remains outside the file batch'
    Assert-Equal $archived.ArchivePath (Join-Path $fixture.Folder "$($current.Replace('/', '-')).zip") 'ZIP name'
    $zip = [IO.Compression.ZipFile]::OpenRead($archived.ArchivePath)
    try {
        $dash = $current.Replace('/', '_')
        Assert-Equal (($zip.Entries | ForEach-Object FullName) -join '|') `
            "$dash Algorithms/Lecture/Handout-11.pdf|$dash Algorithms/Others/Handout-12.pdf|$dash Algorithms/Tutorial/Lab 7.pdf|$dash Algorithms/Tutorial/Week 8.zip|$dash Systems/Lab/Lab-21.pdf" 'ZIP preserves both manual categories'
        $payload = [IO.StreamReader]::new($zip.GetEntry("$dash Algorithms/Tutorial/Week 8.zip").Open())
        try { Assert-Equal $payload.ReadToEnd() 'original-132' 'Archive preserves the transferred file contents' }
        finally { $payload.Dispose() }
    } finally { $zip.Dispose() }
    Check-PartialCleanup $fixture.Folder
    Assert-Equal $downloadLocation.Visible $true 'Finished archive links to its location'
    Write-Output 'PASS organizer uses row clicks, keyboard, scope, visible folder actions, and undo for the semester ZIP'

    $year.SelectedItem = $current.Substring(0, 4)
    $term.SelectedItem = $current
    Wait-ForUi { $tree.Visible -and (Field $pane '_courseId') -eq 101 } 'Algorithms directory'
    $chapter = $tree.Nodes[0]
    Assert-Equal $chapter.Text 'Week 1' 'Course directory still uses the Moodle section'
    $lecture = $chapter.Nodes[0]
    $handout = $chapter.Nodes[1]
    $folder = $chapter.Nodes[2]
    $activity = $chapter.Nodes[3]
    Assert-Equal $selected.Enabled $false 'No selection at first'
    $point = Get-CheckboxPoint $tree $lecture
    if ($null -eq $point) { throw 'The selectable file has no native checkbox hit zone.' }
    if ((Get-CheckboxPoint $tree $chapter) -or (Get-CheckboxPoint $tree $activity)) {
        throw 'A chapter or an unsupported activity shows a checkbox.'
    }
    if (!(Get-CheckboxPoint $tree $folder)) { throw 'The Moodle folder checkbox is missing.' }
    [MoodleBatchWindowFixture]::Click($tree.Handle, $point.X, $point.Y)
    Assert-Equal $lecture.Checked $true 'Native click checks the file'
    Assert-Equal $tree.Visible $true 'Checkbox click does not open a preview'
    Assert-Equal $selected.Text '下载所选 (1)' 'Selection feedback updates in the same event'
    $tree.SelectedNode = $handout
    Send-TreeKey $tree Space
    Assert-Equal $selected.Text '下载所选 (2)' 'Keyboard space toggles the focused file'
    Send-TreeKey $tree Space
    Assert-Equal $selected.Text '下载所选 (1)' 'Keyboard can unselect a file'
    $tree.SelectedNode = $folder
    Send-TreeKey $tree Space
    Assert-Equal $folder.Checked $true 'Folder supports keyboard selection'
    Send-TreeKey $tree Enter
    Assert-Equal $tree.Visible $false 'Enter still opens the selected activity'
    Click-Button (Field $pane '_back')
    Assert-Equal $lecture.Checked $true 'Back preserves checked files'
    Assert-Equal $selected.Enabled $true 'Back restores batch actions'
    if ($null -eq (Get-CheckboxPoint $tree $lecture)) {
        throw 'Returning with a long filename scrolled the checked file checkbox out of view.'
    }
    if ($selected.Top -gt $whole.Top -or ($selected.Top -eq $whole.Top -and $selected.Left -ge $whole.Left)) {
        throw 'The selection download action should lead the course toolbar.'
    }
    if ($selected.Bottom -gt $tree.Top + $tree.Parent.Top -or $tree.Height -lt 70) {
        throw "The toolbar covers the directory at minimum window size: button = $($selected.Bounds), directory = $($tree.Bounds)."
    }
    Write-Output 'PASS native checkbox, keyboard, long name and return-to-directory interactions'

    Start-Case 'checked'
    Start-Download $selected {
        param($dialog)
        $files = Field $dialog '_grid'
        Assert-Equal $files.Rows.Count 3 'Checked folder expands within selected download'
        Click-ReviewCell $files 'Lab 7.pdf' 'Download'
        Assert-Equal ((Review-Row $files 'Lab 7.pdf').Cells['Download'].Value) $false 'The normal download check box still works'
        $organize = Review-Control $dialog 'ToggleDownloadOrganizer'
        Click-Button $organize
        Click-ReviewCell $files 'Lab 7.pdf' 'FileName'
        Click-ReviewCell $files 'Week 8.zip' 'FileName'
        Click-Button (Review-Control $dialog 'MoveDownloadToTutorial')
        Click-Button $organize
        Assert-Equal ((Review-Row $files 'Lab 7.pdf').Cells['Download'].Value) $false 'A moved file stays unchecked'
        Assert-Equal ((Review-Row $files 'Week 8.zip').Cells['Download'].Value) $true 'A moved file stays checked'
    }
    $subset = Wait-Batch 'selected files'
    Check-Requests '11,132'
    Assert-Equal $subset.SavedCount 2 'Only checked files download'
    Assert-Equal @(Get-ChildItem -LiteralPath $fixture.Folder -File -Recurse).Count 2 'Two actual checked files'
    Assert-Equal (Test-Path -LiteralPath (Join-Path $fixture.Folder "$dash Algorithms/Lecture/Handout-11.pdf")) $true 'Selected file is classified'
    Assert-Equal ([IO.File]::ReadAllText((Join-Path $fixture.Folder "$dash Algorithms/Tutorial/Week 8.zip"))) 'original-132' 'Disk uses the manual folder and preserves file bytes'
    Assert-Equal $details.Visible $false 'A classified batch with no failures has no details action'
    Write-Output 'PASS download selection stays independent of organization and uses the confirmed disk path'

    Click-Button (Field $pane '_selectAllFiles')
    Assert-Equal $selected.Text '下载所选 (3)' 'Select all ignores the assignment activity'
    Click-Button (Field $pane '_clearFileSelection')
    Assert-Equal $selected.Text '下载所选 (0)' 'Clear resets the count'
    $lecture.Checked = $true
    Start-Case 'course'
    Start-Download $whole
    $single = Wait-Batch 'whole course'
    Check-Requests '11,12,131,132'
    Assert-Equal $single.SavedCount 4 'Whole course saves resources and folder members'
    Assert-Equal $single.ArchivePath $null 'Single course output is a folder'
    $files = @(Get-ChildItem -LiteralPath $fixture.Folder -File -Recurse)
    Assert-Equal ($files.Name | Sort-Object | Join-String -Separator ',') 'Handout-11.pdf,Handout-12.pdf,Lab 7.pdf,Week 8.zip' 'Course filenames'
    Assert-Equal (Test-Path -LiteralPath (Join-Path $fixture.Folder "$dash Algorithms/Others/Handout-12.pdf")) $true 'Unclear file is saved under Others'
    Write-Output 'PASS download whole course classifies checked and unchecked direct files'

    Assert-Equal $single.ClassificationReviews.Count 1 'Only the unclear file needs review'
    Assert-Equal $single.Failures.Count 0 'An unclear classification is not a transfer failure'
    Assert-Equal $details.Visible $true 'A successful batch can still have classification details'
    Assert-Equal $retry.Visible $false 'Classification reviews do not require retry'
    if ($batchMessage.Text -notmatch '分类待确认 1 份') { throw 'No review count in the batch status.' }
    $reviewText = Read-BatchDetails $details
    if ($reviewText -notmatch '分类待确认（已保存到 Others）' -or $reviewText -notmatch 'Handout-12\.pdf · 类型线索不足') {
        throw "Expected a classification review and its reason, got [$reviewText]."
    }
    Write-Output 'PASS successful downloads can show their classification review and reason'

    Start-Case 'scan-retry' 4
    Start-Download $whole {
        param($dialog)
        $files = Field $dialog '_grid'
        $scanAgain = Field $dialog '_scanAgain'
        Assert-Equal $files.Rows.Count 2 'Folder failure leaves only scanned files visible'
        Assert-Equal $scanAgain.Visible $true 'Scan retry action is visible'
        if ((Field $dialog '_confirm').Text -notmatch '已列出的') { throw 'The partial scope was not shown.' }
        $files.Rows[1].Cells['Download'].Value = $false
        $organize = Review-Control $dialog 'ToggleDownloadOrganizer'
        Click-Button $organize
        Click-ReviewCell $files 'Handout-11.pdf' 'FileName'
        Click-Button (Review-Control $dialog 'MoveDownloadToTutorial')
        Click-Button $organize
        $fixture.Mode = 0
        Click-Button $scanAgain
        Wait-ForUi { $files.Rows.Count -eq 4 -and (Field $dialog '_confirm').Enabled } 'folder rescanned'
        Assert-Equal $files.Rows[1].Cells['Download'].Value $false 'Existing choices survive a scan retry'
        Assert-Equal ((Review-Row $files 'Handout-11.pdf').Cells['Category'].Value) 'Tutorial' 'Manual categories survive a scan retry'
    }
    $rescanned = Wait-Batch 'download after retrying scan'
    Assert-Equal $rescanned.SavedCount 3 'Rescanned folder members were added to the confirmed list'
    Assert-Equal $rescanned.ScanFailures.Count 0 'Scan error is cleared'
    Check-Requests '11,131,132'
    Write-Output 'PASS scan failure is visible and retry keeps download choices and organized folders'

    Start-Case 'cancel-review'
    Start-Download $whole {
        param($dialog)
        Click-Button (Review-Control $dialog 'ToggleDownloadOrganizer')
        Click-ReviewCell (Field $dialog '_grid') 'Handout-11.pdf' 'FileName'
        Click-Button (Review-Control $dialog 'MoveDownloadToTutorial')
        Click-Button ($dialog.Controls.Find('CancelDownloadReview', $true)[0])
    }
    Check-Requests ''
    Assert-Equal (Test-Path -LiteralPath $fixture.Folder) $false 'Cancel review leaves the destination untouched'
    Write-Output 'PASS closing the download review starts no transfers'

    Start-Case 'cancel' 2
    Start-Download $whole
    Wait-ForUi { $fixture.SlowStarted -ne 0 -and $batchProgress.Value -eq 1 } 'second file in progress'
    Assert-Equal $cancel.Visible $true 'A running transfer has a visible cancel action'
    Assert-Equal $whole.Enabled $false 'A second batch cannot start while running'
    Click-Button $cancel
    $stopped = Wait-Batch 'cancel download'
    Assert-Equal $fixture.SlowCancelled 1 'Request observed real cancellation'
    Assert-Equal $stopped.SavedCount 1 'Finished download survives cancellation'
    Assert-Equal $stopped.Cancelled $true 'Cancelled status is surfaced'
    Wait-ForUi { $retry.Enabled } 'retry controls after cancellation'
    Check-PartialCleanup $fixture.Folder
    $fixture.Mode = 0
    Click-Button $retry
    $resumed = Wait-Batch 'resume download'
    Assert-Equal $resumed.SavedCount 4 'Resume completes the batch'
    Check-Requests '11,12,12,131,132'
    Write-Output 'PASS cancel and retry complete only the outstanding file'

    Start-Case 'denied' 1
    Start-Download $whole
    $failed = Wait-Batch 'permission failure'
    Assert-Equal $failed.Failures[0].Error 'PermissionDenied' 'Failure reason'
    Assert-Equal (Field $form '_batchDetails').Visible $true 'Failure details are available'
    Assert-Equal $retry.Enabled $true 'Permission failure is retryable'
    $failureText = Read-BatchDetails $details
    if ($failureText -notmatch '下载失败' -or $failureText -notmatch '当前账户无权访问') {
        throw "Expected a failed transfer and its reason, got [$failureText]."
    }
    $fixture.Mode = 0
    Click-Button $retry
    $retried = Wait-Batch 'retry permission failure'
    Assert-Equal $retried.Failures.Count 0 'Retry clears the failure'
    Check-Requests '11,12,131,132,12'
    Write-Output 'PASS file errors surface a reason and can be retried without repeating successes'

    Start-Case 'expired' 3
    Start-Download $whole
    $expired = Wait-Batch 'expired session'
    Assert-Equal $expired.NeedsLogin $true 'Session expiry reported'
    Assert-Equal $retry.Enabled $false 'Retry awaits session verification'
    Assert-Equal $whole.Enabled $false 'Starting another batch awaits session verification'
    if ($batchMessage.Text -notmatch '刷新课程') { throw 'No session recovery instruction in the batch status.' }
    $fixture.Mode = 0
    Show-OfflineCourses $form
    Assert-Equal $retry.Enabled $true 'Verified course list enables retry'
    Click-Button $retry
    $recovered = Wait-Batch 'resume after refresh'
    Assert-Equal $recovered.SavedCount 4 'Download resumes after session verification'
    Check-Requests '11,12,12,131,132'
    Write-Output 'PASS session expiry waits for refreshed courses before retry'

    $year.SelectedItem = '全部'
    $term.SelectedItem = 'others'
    Wait-ForUi { $tree.Visible -and (Field $pane '_courseId') -eq 104 } 'activity-only course'
    Assert-Equal $whole.Visible $false 'Activity-only course does not offer a file batch'
    $year.SelectedItem = $current.Substring(0, 4)
    $term.SelectedItem = $current
    Wait-ForUi { $tree.Visible -and (Field $pane '_courseId') -eq 101 } 'reopen course after filter change'
    Assert-Equal $selected.Text '下载所选 (0)' 'Switching courses clears the previous selection'
    Start-Case 'account-change' 2
    Start-Download $whole
    Wait-ForUi { $fixture.SlowStarted -ne 0 } 'account change while a file request is in flight'
    [void]$formType.GetMethod('ClearCourses', $flags).Invoke($form, @($true))
    Wait-ForUi { $fixture.SlowCancelled -eq 1 -and $null -eq (Field $form '_batchCancellation') } 'account batch cancellation'
    Assert-Equal $status.Visible $false 'Account change hides the preceding batch'
    Assert-Equal (Field $form '_batchJob') $null 'Account change releases the old queue'
    Check-PartialCleanup $fixture.Folder
    Write-Output 'PASS changing accounts cancels the batch and clears its state'

    Show-OfflineCourses $form
    Wait-ForUi { $tree.Visible } 'directory for closing test'
    Start-Case 'close' 2
    Start-Download $whole
    Wait-ForUi { $fixture.SlowStarted -ne 0 } 'request before window close'
    $form.Close()
    Wait-ForUi { $form.IsDisposed -and $fixture.SlowCancelled -eq 1 } 'window closure after partial cleanup'
    Check-PartialCleanup $fixture.Folder
    Write-Output 'PASS closing the window cancels and cleans the staging file'
    Write-Output '12/12 batch WinForms scenarios passed.'
} finally {
    if ($form -and !$form.IsDisposed) {
        $form.Close()
        Wait-ForUi { $form.IsDisposed } 'fixture window cleanup'
    }
    if ($uiContext) { $uiContext.Dispose() }
    $tempPath = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    $actual = (Resolve-Path -LiteralPath $tempRoot.FullName).Path
    if (![string]::Equals([IO.Path]::GetDirectoryName($actual).TrimEnd('\'), $tempPath.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase) -or
        ![IO.Path]::GetFileName($actual).StartsWith('moodle-batch-ui-', [StringComparison]::Ordinal)) {
        throw "Unexpected fixture directory: $actual"
    }
    [IO.Directory]::Delete($actual, $true)
}

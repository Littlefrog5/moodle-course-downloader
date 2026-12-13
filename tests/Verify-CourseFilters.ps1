[CmdletBinding()]
param(
    [string]$PublishDirectory = (Join-Path $PSScriptRoot '../artifacts/win-x64-semester-title-formats')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') {
    throw 'Run this WinForms test with pwsh -Sta.'
}

Add-Type -AssemblyName System.Windows.Forms
foreach ($library in @('Microsoft.Web.WebView2.Core', 'Microsoft.Web.WebView2.WinForms',
        'MoodleCourseDownloader.Core', 'MoodleCourseDownloader')) {
    $assemblyPath = (Resolve-Path -LiteralPath (Join-Path $PublishDirectory "$library.dll")).Path
    [void][Reflection.Assembly]::LoadFrom($assemblyPath)
}

$form = [MoodleCourseDownloader.MainForm]::new()
$formType = $form.GetType()
$privateInstance = [Reflection.BindingFlags]'Instance, NonPublic'
$render = $formType.GetMethod('RenderMainResult', $privateInstance)
$courseResultProperty = [MoodleCourseDownloader.Core.MoodleProbeResult].GetProperty('Courses')
$grid = $formType.GetField('_courseGrid', $privateInstance).GetValue($form)
$termFilter = $formType.GetField('_semesterFilter', $privateInstance).GetValue($form)
$filterBar = $termFilter.Parent
$yearFilter = $filterBar.Controls | Where-Object AccessibleName -eq '学年'
$countLabel = $formType.GetField('_filteredCountLabel', $privateInstance).GetValue($form)

function New-Course([long]$number, [string]$name, $startDate = $null, $endDate = $null) {
    $course = [MoodleCourseDownloader.Core.CourseSample]::new($number, $name)
    if ($null -ne $startDate) { $course.StartDate = $startDate }
    if ($null -ne $endDate) { $course.EndDate = $endDate }
    $course
}

function Show-Result([MoodleCourseDownloader.Core.ProbeStatus]$status,
        [MoodleCourseDownloader.Core.CourseSample[]]$courses = @()) {
    $result = [MoodleCourseDownloader.Core.MoodleProbeResult]::new($status, $null, $null)
    $courseResultProperty.SetValue($result, $courses)
    [void]$render.Invoke($form, @($result, $null))
}

function Assert-Equal($actual, $expected, [string]$description) {
    if (($actual -join ',') -cne ($expected -join ',')) {
        throw "$description expected [$($expected -join ',')], got [$($actual -join ',')]."
    }
}

function Assert-CourseIds([long[]]$expected) {
    Assert-Equal @($grid.Rows | ForEach-Object { $_.Cells[1].Value }) $expected 'Visible course IDs'
}

function Select-Filter([Windows.Forms.ComboBox]$filter, [string]$option) {
    $index = $filter.Items.IndexOf($option)
    if ($index -lt 0) {
        throw "Missing option $option in $($filter.AccessibleName)."
    }
    $filter.SelectedIndex = $index
}

try {
    # Show the layout without running the saved-session check or contacting Moodle.
    $startup = $formType.GetMethod('OnFirstShown', $privateInstance).CreateDelegate([EventHandler], $form)
    $form.remove_Shown($startup)
    $form.ShowInTaskbar = $false
    $form.Opacity = 0
    $form.Size = $form.MinimumSize
    $form.Show()
    [Windows.Forms.Application]::DoEvents()

    $uncategorized = @(
        (New-Course 1 '无学期标记'),
        (New-Course 2 '2026/12 十二月'),
        (New-Course 3 '2025/09 与 2026/09'),
        (New-Course 4 '2026/02 与 2026/04'),
        (New-Course 5 '12026/09 及 2026/090'),
        (New-Course 6 '2026/07 其他月份')
    )
    Show-Result Success $uncategorized
    Assert-Equal @($termFilter.Items) @('全部', 'others') 'Uncategorized term options'
    Assert-Equal @($yearFilter.Items) @('全部') 'Uncategorized year options'
    Select-Filter $termFilter 'others'
    Assert-CourseIds @(1, 2, 3, 4, 5, 6)
    Assert-Equal $countLabel.Text '显示 6 / 6 门' 'Uncategorized count'
    Write-Output 'PASS others includes December, absent, malformed and ambiguous dates'

    $singleYear = @(
        (New-Course 21 '2026/02 Core'),
        (New-Course 22 '2026/04 Core'),
        (New-Course 23 '2026/09 Core'),
        (New-Course 24 '2026&#47;09 Title (2026/09)')
    ) + $uncategorized[0..1]
    Show-Result Success $singleYear
    Assert-Equal @($yearFilter.Items) @('全部', '2026') 'Single-year options'
    Select-Filter $yearFilter '2026'
    Assert-Equal @($termFilter.Items) @('全部', '2026/09', '2026/04', '2026/02') 'Single-year term options'
    Assert-Equal $termFilter.SelectedItem '全部' 'Global others selection clears when selecting a year'
    Assert-CourseIds @(21, 22, 23, 24)
    Select-Filter $termFilter '2026/09'
    Assert-CourseIds @(23, 24)
    Assert-Equal $grid.Rows[1].Cells[0].Value '2026/09 Title (2026/09)' 'Decoded course name'
    Assert-Equal $countLabel.Text '显示 2 / 6 门' 'Single-year term count'
    Write-Output 'PASS one year plus others, including a decoded title with a repeated term'

    $twoYears = $singleYear + @((New-Course 51 '2025/09 Core'), (New-Course 52 '2025/12 Core'))
    Show-Result Success $twoYears
    Select-Filter $yearFilter '全部'
    Assert-Equal @($yearFilter.Items) @('全部', '2026', '2025') 'Two-year options'
    Assert-Equal @($termFilter.Items) @('全部', '2026/09', '2026/04', '2026/02', '2025/09', 'others') 'Two-year term options'
    Assert-CourseIds @(23, 24)
    Select-Filter $termFilter '2025/09'
    Assert-CourseIds @(51)
    Select-Filter $termFilter 'others'
    Assert-CourseIds @(1, 2, 52)
    Write-Output 'PASS 2025/09 and 2026/09 select different courses'

    $threeYears = $twoYears + @((New-Course 41 '2024/04 Core'), (New-Course 42 '2024/09 Core'))
    Show-Result Success $threeYears
    Assert-Equal @($yearFilter.Items) @('全部', '2026', '2025', '2024') 'Three-year options'
    Select-Filter $yearFilter '2024'
    Assert-Equal @($termFilter.Items) @('全部', '2024/09', '2024/04') 'Third year term options'
    Assert-CourseIds @(41, 42)
    Select-Filter $termFilter '2024/04'
    Assert-CourseIds @(41)
    Select-Filter $yearFilter '2025'
    Assert-Equal $termFilter.SelectedItem '全部' 'Incompatible term resets after changing year'
    Assert-CourseIds @(51)
    Select-Filter $yearFilter '全部'
    Assert-CourseIds @(21, 22, 23, 24, 1, 2, 51, 52, 41, 42)
    Assert-Equal $countLabel.Text '' 'All courses count label'
    Write-Output 'PASS three years, year-scoped terms and resetting both filters'

    Select-Filter $yearFilter '2026'
    Select-Filter $termFilter '2026/09'
    if (!$filterBar.Visible -or !$grid.Visible -or $yearFilter.Right -ge $termFilter.Left -or
            $termFilter.Bottom -gt $filterBar.ClientSize.Height -or $countLabel.Right -gt $filterBar.ClientSize.Width) {
        throw "Minimum window layout: bar $($filterBar.Visible) $($filterBar.ClientSize), grid $($grid.Visible), year $($yearFilter.Bounds), term $($termFilter.Bounds), count $($countLabel.Bounds)."
    }
    $anonymous = [MoodleCourseDownloader.Core.MoodleProbeResult]::new('AuthenticationRequired', $null, $null)
    [void]$formType.GetMethod('ShowComparisonResult', $privateInstance).Invoke($form, @($anonymous))
    Assert-CourseIds @(23, 24)
    Assert-Equal $yearFilter.SelectedItem '2026' 'Year after anonymous comparison'
    Assert-Equal $termFilter.SelectedItem '2026/09' 'Term after anonymous comparison'
    Write-Output 'PASS minimum window layout and filters after anonymous comparison'

    Show-Result NetworkError
    Assert-CourseIds @()
    Assert-Equal $filterBar.Visible $false 'Filters during a network failure'
    Show-Result Success $threeYears
    Assert-Equal $yearFilter.SelectedItem '2026' 'Year after retry'
    Assert-Equal $termFilter.SelectedItem '2026/09' 'Term after retry'
    Assert-CourseIds @(23, 24)
    Show-Result Success @($threeYears | Where-Object Id -NotIn @(23, 24))
    Assert-Equal $yearFilter.SelectedItem '2026' 'Year after losing the selected term'
    Assert-Equal $termFilter.SelectedItem '全部' 'Selected term disappeared'
    Assert-CourseIds @(21, 22)
    Show-Result Success @($threeYears | Where-Object Id -NotIn @(21, 22, 23, 24))
    Assert-Equal $yearFilter.SelectedItem '全部' 'Selected year disappeared'
    Assert-CourseIds @(1, 2, 51, 52, 41, 42)
    Write-Output 'PASS retry retains filters and refresh drops missing filter values'

    Show-Result NoCourses
    Assert-CourseIds @()
    Assert-Equal $filterBar.Visible $false 'Filters with no courses'
    Assert-Equal $grid.Visible $false 'Grid with no courses'
    Write-Output 'PASS no courses hides the filters and grid'

    $cst210 = New-Course 13848 'CST210 OOP-Java (CYS) Dr Nahar 09_2026'
    Show-Result Success @($cst210, (New-Course 51 '2025/09 Core'))
    Select-Filter $yearFilter '2026'
    Select-Filter $termFilter '2026/09'
    Assert-CourseIds @(13848)
    Assert-Equal $grid.Rows[0].Cells[0].Value $cst210.Name 'CST210 display name'
    Assert-Equal $grid.Columns[2].Visible $false 'No course inferred by date'
    Write-Output 'PASS CST210 is in 2026/09 with its original display name'

    $fallStart = [DateTimeOffset]::new(2026, 9, 27, 0, 0, 0, [TimeSpan]::FromHours(8))
    $fallEnd = [DateTimeOffset]::new(2027, 1, 10, 0, 0, 0, [TimeSpan]::FromHours(8))
    $unclear = New-Course 100 'Course with dates but no term' $fallStart $fallEnd
    $missingEnd = New-Course 101 'Course with no end date' $fallStart
    $explicitDecember = New-Course 102 'Course 12_2026' $fallStart $fallEnd
    Show-Result Success @($cst210, $unclear, $missingEnd, $explicitDecember)
    Assert-Equal $yearFilter.SelectedItem '2026' 'Year retained with inferred courses'
    Assert-Equal $termFilter.SelectedItem '2026/09' 'Term retained with inferred courses'
    Assert-CourseIds @(13848, 100)
    Assert-Equal $grid.Columns[2].Visible $true 'Visible date inference indicator'
    Assert-Equal $grid.Rows[0].Cells[2].Value '' 'No date inference indicator for title match'
    Assert-Equal $grid.Rows[1].Cells[2].Value '按日期推断' 'Date inference indicator'
    Assert-Equal $grid.Rows[1].Cells[0].Value $unclear.Name 'Inferred course display name'
    Select-Filter $yearFilter '全部'
    Select-Filter $termFilter 'others'
    Assert-CourseIds @(101, 102)
    Assert-Equal $grid.Columns[2].Visible $false 'Date inference column hidden in others'
    Write-Output 'PASS only a course inferred by its dates shows the indicator'

    $malayStart = [DateTimeOffset]::new(2025, 9, 9, 0, 0, 0, [TimeSpan]::FromHours(8))
    $malayEnd = [DateTimeOffset]::new(2026, 1, 31, 0, 0, 0, [TimeSpan]::FromHours(8))
    $malay = New-Course 11308 'MPU1.1-I BAHASA MELAYU KOMUNIKASI 2 09/2025 (MARYANI AHMAD)' $malayStart $malayEnd
    $orientation = New-Course 11218 '2025级中国学生入学材料'
    Show-Result Success @($cst210, $malay, $orientation)
    Select-Filter $yearFilter '2025'
    Select-Filter $termFilter '2025/09'
    Assert-CourseIds @(11308)
    Assert-Equal $grid.Rows[0].Cells[0].Value $malay.Name 'Malay course display name'
    Assert-Equal $grid.Columns[2].Visible $false 'The Malay course is classified by title'
    Select-Filter $yearFilter '全部'
    Select-Filter $termFilter 'others'
    Assert-CourseIds @(11218)
    Write-Output 'PASS course 11308 appears in 2025/09 and only course 11218 is in others'

    Write-Output '10/10 WinForms scenarios passed.'
}
finally {
    $form.Dispose()
}

# Read-only contract drift check. Keep the dynamic dispatch patterns explicit.
$ErrorActionPreference = 'Stop'
$src = Join-Path $PSScriptRoot '../src/MoodleCourseDownloader'
$workspace = Join-Path $src 'Workspace'
$protocol = Get-Content "$src/WorkspaceProtocol.cs" -Raw
function Names($text, $pattern) {
    foreach ($match in [regex]::Matches($text, $pattern)) { $match.Groups[1].Value }
}
function Declared($field) {
    $array = [regex]::Match($protocol, "(?s)\b$field = \[(.*?)\];").Groups[1].Value
    $names = @(Names $array '"([\w.-]+)"')
    if (!$names.Count -or ($names | Sort-Object -CaseSensitive -Unique).Count -ne $names.Count) { throw "Empty or duplicate $field" }
    $names
}
function CompareNames($label, $expected, $actual) {
    $delta = Compare-Object -CaseSensitive ($expected | Sort-Object -CaseSensitive -Unique) ($actual | Sort-Object -CaseSensitive -Unique)
    if ($delta) { throw "$label drift: $($delta | Out-String)" }
    "PASS $label ($($expected.Count))"
}
$resources = @(Declared Resources)
$html = Get-Content "$workspace/index.html" -Raw
$refs = @('index.html') + @(Names $html '<(?:script defer src|link rel="stylesheet" href|img class="brand-icon" src)="([\w.-]+)"')
if (($resources.Where({ $_ -like '*.svg' }) -join ',') -cne 'Moodly.svg') { throw 'Only the approved brand SVG may be served.' }
if (($refs -join ',') -cne ($resources -join ',')) { throw 'HTML resource order does not match host list' }
CompareNames 'Workspace resources' $resources (Get-ChildItem $workspace -File).Name
$upgrade = Get-Content "$PSScriptRoot/../packaging/Upgrade.nsh" -Raw
CompareNames 'Installer workspace checks' $resources @(Names $upgrade '!insertmacro RequireUpgradePayloadFile "Workspace\\([\w.-]+)"')
$actions = @(Declared Actions)
$events = @(Declared Events)
$hostCode = Get-Content "$src/WorkspaceForm.cs" -Raw
$switch = [regex]::Match($hostCode, '(?s)HandleActionAsync\(string\?.*?action switch\s*\{(.*?)\n    \};').Groups[1].Value
$dispatch = @(Names $switch '(?m)(?:^\s*| or )"(\w+)"')
$dispatch += @(Names $hostCode 'if \(action [!=]= "(\w+)"(?: && [^\n]*)?\)\s*(?:\{|return;)')
CompareNames 'Host action dispatch' $actions $dispatch
$forms = (Get-ChildItem "$src/WorkspaceForm*.cs" | Get-Content -Raw) -join "`n"
CompareNames 'Host event producers' $events @(Names $forms '\bSend\("(\w+)"')
$handlers = @(Names (Get-Content "$workspace/messages.js" -Raw) '(?m)^    (\w+)(?=[:,]|\r?$)')
CompareNames 'Page event handlers' $events $handlers
$js = (Get-ChildItem "$workspace/*.js" | Get-Content -Raw) -join "`n"
$sent = @(Names $js "\b(?:send|sendDeepAction|requestPicker)\('([\w]+)'")
$sent += @(Names $js "(?:openReview|beginReviewRequest)\(\{[^}]*\}, '(\w+)'")
$sent += @(Names $js "beginReviewRequest\(data, action = '(\w+)'")
$sent += @(Names $js "\['deep\w+', '(deep\w+)'\]")
$firstRun = [regex]::Match($js, '(?s)Object.entries\(\{ openFirstRun: (.*?)\}\)').Value
$sent += @(Names $firstRun "\b\w+: '(firstRun\w+)'")
$account = [regex]::Match($js, 'send\(editingAccount \? [^,]+').Value
$sent += @(Names $account "'(account\w+)'")
# The old comparison action is host-only; its response stays supported.
CompareNames 'Page action producers' @($actions | Where-Object { $_ -cne 'compare' }) $sent

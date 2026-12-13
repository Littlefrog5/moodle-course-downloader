[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string[]] $CoreLogs,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string[]] $WorkspaceLogs,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string[]] $BaselineCoreLogs,
    [ValidateRange(1, 1000)][double] $LibraryRegressionPercent = 50
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Number([object] $value, [string] $label) {
    if ($null -eq $value -or $value -is [bool]) { throw "Invalid numeric value for $label." }
    $parsed = 0.0
    $text = [Convert]::ToString($value, [Globalization.CultureInfo]::InvariantCulture)
    if (-not [double]::TryParse($text, [Globalization.NumberStyles]::Float,
            [Globalization.CultureInfo]::InvariantCulture, [ref]$parsed) -or
        -not [double]::IsFinite($parsed) -or $parsed -lt 0) {
        throw "Invalid numeric value for $($label): '$text'."
    }
    return $parsed
}

function Count([object] $value, [string] $label) {
    $number = Number $value $label
    if ($number -ne [math]::Truncate($number) -or $number -gt [long]::MaxValue) {
        throw "Invalid integer count for $($label): '$value'."
    }
    return [long]$number
}

function Paths([string[]]$items, [string]$label, [int]$minimum) {
    if ($items.Count -lt $minimum) { throw "$label requires at least $minimum files; got $($items.Count)." }
    $result = [Collections.Generic.List[string]]::new()
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($item in $items) {
        if ([string]::IsNullOrWhiteSpace($item)) { throw "$label contains an empty path." }
        $path = (Resolve-Path -LiteralPath $item -ErrorAction Stop).Path
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "$label path is not a file: $item" }
        if (-not $seen.Add($path)) { throw "$label repeats file: $path" }
        if ((Get-Item -LiteralPath $path).Length -eq 0) { throw "$label contains an empty file: $path" }
        $result.Add($path)
    }
    return $result.ToArray()
}

function ReadCore([string]$path) {
    $scanSizes = @(12, 100, 500, 1000, 5000)
    $librarySizes = @(100, 10000, 50000, 100000)
    $scans = [Collections.Generic.Dictionary[int,object]]::new()
    $libraries = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    $lineNo = 0
    foreach ($line in [IO.File]::ReadLines($path)) {
        $lineNo++
        $text = $line.Trim()
        if ($text.StartsWith('scan n=', [StringComparison]::Ordinal)) {
            $m = [regex]::Match($text, '^scan\s+n=(?<n>\d+)\s+ms=(?<ms>\S+)\s+allocatedMiB=(?<alloc>\S+)\s+partial=(?<partial>\d+)\s+rows=(?<rows>\d+)\s+requests=(?<requests>\d+)\s+handlers=(?<handlers>\d+)\s*$')
            if (-not $m.Success) { throw "Malformed Core scan row in $path line $lineNo." }
            $n = [int](Count $m.Groups['n'].Value "Core n, $path line $lineNo")
            if ($n -notin $scanSizes) { throw "Unexpected Core scan n=$n in $path." }
            if ($scans.ContainsKey($n)) { throw "Duplicate Core scan n=$n in $path." }
            $requests = Count $m.Groups['requests'].Value "requests, $path line $lineNo"
            if ($requests -gt $n) { throw "Core requests $requests exceed n=$n in $path." }
            $scans.Add($n, [pscustomobject]@{
                Ms = Number $m.Groups['ms'].Value "scan ms, $path line $lineNo"
                Alloc = Number $m.Groups['alloc'].Value "allocatedMiB, $path line $lineNo"
                Partial = Count $m.Groups['partial'].Value "partial, $path line $lineNo"
                Rows = Count $m.Groups['rows'].Value "rows, $path line $lineNo"
                Requests = $requests
                Handlers = Count $m.Groups['handlers'].Value "handlers, $path line $lineNo"
            })
        }
        elseif ($text.StartsWith('library n=', [StringComparison]::Ordinal)) {
            $m = [regex]::Match($text, '^library\s+n=(?<n>\d+)\s+lookup1000ms=(?<lookup>\S+)\s+observe(?<count>\d+)ms=(?<observe>\S+)\s*$')
            if (-not $m.Success) { throw "Malformed Core library row in $path line $lineNo." }
            $n = [int](Count $m.Groups['n'].Value "library n, $path line $lineNo")
            if ($n -notin $librarySizes) { throw "Unexpected Core library n=$n in $path." }
            $observeCount = [int](Count $m.Groups['count'].Value "observe count, $path line $lineNo")
            $expectedCount = if ($n -eq 100) { 100 } else { 500 }
            if ($observeCount -ne $expectedCount) { throw "Unexpected observe count $observeCount for n=$n in $path." }
            $key = "$n|$observeCount"
            if ($libraries.ContainsKey($key)) { throw "Duplicate Core library sample $key in $path." }
            $libraries.Add($key, [pscustomobject]@{
                Lookup = Number $m.Groups['lookup'].Value "lookup ms, $path line $lineNo"
                Observe = Number $m.Groups['observe'].Value "observe ms, $path line $lineNo"
            })
        }
    }
    foreach ($n in $scanSizes) {
        if (-not $scans.ContainsKey($n)) { throw "Core log $path is missing scan n=$n." }
    }
    foreach ($n in $librarySizes) {
        $c = if ($n -eq 100) { 100 } else { 500 }
        if (-not $libraries.ContainsKey("$n|$c")) { throw "Core log $path is missing library n=$n observe$c." }
    }
    if ($scans.Count -ne $scanSizes.Count -or $libraries.Count -ne $librarySizes.Count) {
        throw "Core log $path has an incomplete or unexpected sample set."
    }
    return [pscustomobject]@{ Scans = $scans; Libraries = $libraries }
}

function ReadWorkspace([string]$path) {
    $sizes = @(100, 500, 1000, 5000)
    $samples = [Collections.Generic.Dictionary[int,object]]::new()
    $lineNo = 0
    foreach ($line in [IO.File]::ReadLines($path)) {
        $lineNo++
        $text = $line.Trim()
        if ($text -notmatch '^\{\s*"n"\s*:') { continue }
        try { $row = ConvertFrom-Json -InputObject $text -AsHashtable -ErrorAction Stop }
        catch { throw "Invalid Workspace JSON in $path line $lineNo - $($_.Exception.Message)" }
        if ($row -isnot [System.Collections.IDictionary]) { throw "Workspace row is not an object in $path line $lineNo." }
        foreach ($field in @('n','initial','updates','filters','retained')) {
            if ($row.Keys -notcontains $field) { throw "Workspace row in $path line $lineNo lacks $field." }
        }
        $n = [int](Count $row['n'] "Workspace n, $path line $lineNo")
        if ($n -notin $sizes) { throw "Unexpected Workspace n=$n in $path." }
        if ($samples.ContainsKey($n)) { throw "Duplicate Workspace n=$n in $path." }
        [void](Number $row['initial'] "initial ms, $path line $lineNo")
        $arrays = @{}
        foreach ($field in @('updates','filters','retained')) {
            $v = $row[$field]
            if ($null -eq $v -or $v -is [string] -or $v -isnot [Collections.IEnumerable]) {
                throw "Workspace $field must be an array in $path line $lineNo."
            }
            $a = @($v)
            if ($a.Count -lt 3) { throw "Workspace $field needs at least 3 repetitions in $path line $lineNo." }
            $arrays[$field] = $a
        }
        if ($arrays.updates.Count -ne $arrays.filters.Count -or $arrays.updates.Count -ne $arrays.retained.Count) {
            throw "Workspace repetition counts differ in $path line $lineNo."
        }
        $updates = [Collections.Generic.List[double]]::new()
        foreach ($v in $arrays.updates) { $updates.Add((Number $v "update ms, $path line $lineNo")) }
        $filters = [Collections.Generic.List[double]]::new()
        foreach ($v in $arrays.filters) { $filters.Add((Number $v "filter ms, $path line $lineNo")) }
        $retained = [Collections.Generic.List[long]]::new()
        foreach ($v in $arrays.retained) {
            $count = Count $v "retained rows, $path line $lineNo"
            if ($count -ne ($n - 1)) { throw "Workspace n=$n must reuse n-1 rows; got $count in $path line $lineNo." }
            $retained.Add($count)
        }
        $samples.Add($n, [pscustomobject]@{ Updates=$updates.ToArray(); Filters=$filters.ToArray() })
    }
    foreach ($n in $sizes) {
        if (-not $samples.ContainsKey($n)) { throw "Workspace log $path is missing n=$n." }
    }
    if ($samples.Count -ne $sizes.Count) { throw "Workspace log $path has an incomplete sample set." }
    return [pscustomobject]@{ Samples=$samples }
}

function Median([double[]]$values) {
    if ($values.Count -eq 0) { throw 'Cannot calculate median of an empty sample.' }
    [double[]]$sorted = @($values)
    [Array]::Sort($sorted)
    $mid = [int][math]::Floor($sorted.Count / 2)
    if ($sorted.Count % 2) { return $sorted[$mid] }
    return ($sorted[$mid - 1] + $sorted[$mid]) / 2
}

try {
    if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'Requires PowerShell 7 or newer.' }
    $corePaths = Paths $CoreLogs 'CoreLogs' 3
    $workspacePaths = Paths $WorkspaceLogs 'WorkspaceLogs' 3
    $baselinePaths = Paths $BaselineCoreLogs 'BaselineCoreLogs' 1
    $core = [Collections.Generic.List[object]]::new()
    foreach ($p in $corePaths) { $core.Add((ReadCore $p)) }
    $workspace = [Collections.Generic.List[object]]::new()
    foreach ($p in $workspacePaths) { $workspace.Add((ReadWorkspace $p)) }
    $baseline = [Collections.Generic.List[object]]::new()
    foreach ($p in $baselinePaths) { $baseline.Add((ReadCore $p)) }

    $failures = [Collections.Generic.List[string]]::new()
    $warnings = [Collections.Generic.List[string]]::new()
    Write-Host 'Performance regression summary'
    Write-Host "Samples: Core=$($core.Count), Workspace=$($workspace.Count), baseline=$($baseline.Count); medians use all repetitions."
    Write-Host 'Core scan medians (ms) and HTTP request counts:'
    foreach ($n in @(12,100,500,1000,5000)) {
        $times = @($core | ForEach-Object { [double]$_.Scans[$n].Ms })
        $req = @($core | ForEach-Object { [double]$_.Scans[$n].Requests })
        Write-Host ('  n={0,-5} scan={1,8:N2} ms  requests median={2}/{3}, max={4}/{3}' -f
            $n,(Median $times),(Median $req),$n,[long](($req|Measure-Object -Maximum).Maximum))
    }
    Write-Host 'Workspace medians (ms):'
    foreach ($n in @(100,500,1000,5000)) {
        $updates = [Collections.Generic.List[double]]::new()
        $filters = [Collections.Generic.List[double]]::new()
        foreach ($sample in $workspace) {
            foreach ($v in $sample.Samples[$n].Updates) { $updates.Add([double]$v) }
            foreach ($v in $sample.Samples[$n].Filters) { $filters.Add([double]$v) }
        }
        $um = Median $updates.ToArray()
        $fm = Median $filters.ToArray()
        $line = '  n={0,-5} update={1,8:N2}  filter={2,8:N2}' -f $n,$um,$fm
        if ($n -eq 1000 -or $n -eq 5000) {
            $ul = if ($n -eq 1000) { 100.0 } else { 600.0 }
            $fl = if ($n -eq 1000) { 150.0 } else { 400.0 }
            $line += '  limits <{0:N0}/{1:N0} ms' -f $ul,$fl
            if ($um -ge $ul) { $failures.Add("Workspace n=$n update median $($um.ToString('F2')) ms must be below $ul ms.") }
            if ($fm -ge $fl) { $failures.Add("Workspace n=$n filter median $($fm.ToString('F2')) ms must be below $fl ms.") }
        }
        Write-Host $line
    }

    Write-Host "Library warnings at +$LibraryRegressionPercent% versus baseline:"
    foreach ($n in @(100,10000,50000,100000)) {
        $c = if ($n -eq 100) { 100 } else { 500 }
        $key = "$n|$c"
        $lookup = Median @($core | ForEach-Object { [double]$_.Libraries[$key].Lookup })
        $baseLookup = Median @($baseline | ForEach-Object { [double]$_.Libraries[$key].Lookup })
        $observe = Median @($core | ForEach-Object { [double]$_.Libraries[$key].Observe })
        $baseObserve = Median @($baseline | ForEach-Object { [double]$_.Libraries[$key].Observe })
        if ($baseLookup -le 0 -or $baseObserve -le 0) { throw "Baseline timings must be positive for library n=$n." }
        $lp = 100 * ($lookup - $baseLookup) / $baseLookup
        $op = 100 * ($observe - $baseObserve) / $baseObserve
        Write-Host ('  n={0,-6} lookup1000 {1:N2}/{2:N2} ms ({3:+0.0;-0.0;0.0}%)  observe{4} {5:N2}/{6:N2} ms ({7:+0.0;-0.0;0.0}%)' -f
            $n,$lookup,$baseLookup,$lp,$c,$observe,$baseObserve,$op)
        if ($lp -ge $LibraryRegressionPercent) { $warnings.Add("Library lookup1000 n=$n regressed $($lp.ToString('F1'))%.") }
        if ($op -ge $LibraryRegressionPercent) { $warnings.Add("Library observe$c n=$n regressed $($op.ToString('F1'))%.") }
    }
    foreach ($w in $warnings) { Write-Host "WARNING: $w" -ForegroundColor Yellow }
    foreach ($f in $failures) { Write-Host "FAIL: $f" -ForegroundColor Red }
    if ($failures.Count) {
        Write-Host "RESULT: FAIL ($($failures.Count) threshold failure(s))." -ForegroundColor Red
        exit 1
    }
    if ($warnings.Count) { Write-Host "RESULT: PASS with $($warnings.Count) library warning(s)." -ForegroundColor Yellow }
    else { Write-Host 'RESULT: PASS' -ForegroundColor Green }
    exit 0
}
catch {
    Write-Host "FAIL: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host 'RESULT: FAIL (invalid or incomplete input).' -ForegroundColor Red
    exit 1
}

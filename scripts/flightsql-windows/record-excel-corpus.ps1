# Records the Excel corpus (design 92 §7): runs the M tests through PQTest with its folding diagnostics on,
# keeps the outputs PQTest writes (.pqout beside each query, the result; .diagnostics in the diagnostics
# folder, the SQL Power Query sent), copies each statement into corpus/excel as a .sql file, and records its
# rows through the ODBC driver as a .rows.json file beside it. Every other test run then replays those
# statements through the endpoint. What is recorded is printed, so that the job's log alone shows it.
#
# Run by the flight-sql-windows job when no recording exists, or with its "record" input; never by hand on a
# machine without the job's setup. The recording is uploaded as an artifact for a maintainer to read and
# commit: nothing here writes SQL by hand.
param(
    [Parameter(Mandatory)] [string] $PQTest,
    [Parameter(Mandatory)] [string] $Extension,
    [Parameter(Mandatory)] [string] $Results
)
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '../..')
$tests = Join-Path $root 'dotnet/tests/Chalk.FlightSql.Windows.Tests/M'
$diagnostics = Join-Path $tests 'diagnostics'
$corpus = Join-Path $root 'corpus/excel'

function Show-Files([string] $title, $files, [int] $most = 4000) {
    foreach ($file in $files) {
        Write-Output "::group::$title $($file.Name)"
        $text = Get-Content $file.FullName -Raw
        if ($text.Length -gt $most) { $text = $text.Substring(0, $most) + "`n... ($($text.Length) characters in all)" }
        Write-Output $text
        Write-Output '::endgroup::'
    }
}

# A fresh recording: the outputs of the last one would otherwise be compared rather than written. The
# refusals the ODBC tests recorded earlier in the job are theirs, and stay.
Get-ChildItem $tests -Include '*.pqout', '*.diagnostics' -Recurse | Remove-Item
New-Item -ItemType Directory -Force -Path $diagnostics | Out-Null
if (Test-Path $corpus) { Get-ChildItem $corpus -Directory | Where-Object Name -ne 'refusals' | Remove-Item -Recurse }

# PQTest's folder for intermediate results, which also takes what it printed: made here, since nothing else has.
New-Item -ItemType Directory -Force -Path $Results | Out-Null
# What this version of PQTest takes, for the job's log: its options have changed between versions, and
# 2.160.2 refused the documented -dc on the command line.
& $PQTest run-compare --help

# The run's settings go in a file. The folder for diagnostics goes on the command line: naming one is what
# turns the folding diagnostics on in this version, which writes none for the settings file's channel alone.
$settings = Join-Path $Results 'record.settings.json'
@{
    ExtensionPaths = @("$Extension")
    QueryFilePath = "$tests"
    DiagnosticChannels = @('Odbc')
    IntermediateTestResultsFolder = "$Results"
    PersistIntermediateTestResults = $true
} | ConvertTo-Json | Set-Content -Path $settings
& $PQTest run-compare -sf $settings -dfp $diagnostics -p | Tee-Object -FilePath (Join-Path $Results 'record.json')
if ($LASTEXITCODE -ne 0) { Write-Output "::warning::PQTest exited $LASTEXITCODE while recording; read record.json" }

# What each query returned. A query that failed is recorded too, as its error: read these before the SQL.
Show-Files 'result of' (Get-ChildItem $tests -Filter '*.pqout')

# The diagnostics folder first; beside the queries and the intermediate folder are where other versions put them.
$found = @(Get-ChildItem $diagnostics -Filter '*.diagnostics' -Recurse)
if ($found.Count -eq 0) { $found = @(Get-ChildItem $tests -Filter '*.diagnostics') }
if ($found.Count -eq 0) { $found = @(Get-ChildItem $Results -Filter '*.diagnostics' -Recurse) }
if ($found.Count -eq 0) {
    Write-Output 'files PQTest left:'
    Get-ChildItem $tests, $Results -Recurse -File | ForEach-Object { Write-Output "  $($_.FullName) ($($_.Length) bytes)" }
    throw 'PQTest wrote no ODBC diagnostics: no statement was recorded.'
}
Show-Files 'SQL sent for' $found 20000
foreach ($file in $found) {
    $name = $file.Name -replace '^ChalkQLTest\.', '' -replace '(\.query)?(\.odbc)?\.diagnostics$', ''
    $folder = New-Item -ItemType Directory -Force -Path (Join-Path $corpus $name)
    $n = 0
    foreach ($event in (Get-Content $file.FullName -Raw | ConvertFrom-Json)) {
        if (-not $event.Command) { continue }
        $n++
        Set-Content -Path (Join-Path $folder ('{0:D2}.sql' -f $n)) -Value $event.Command -NoNewline
    }
}

# The rows of each statement, through the driver.
$env:CHALK_FLIGHTSQL_RECORD = '1'
dotnet test (Join-Path $root 'dotnet/tests/Chalk.FlightSql.Windows.Tests') -c Release --no-build --filter 'FullyQualifiedName~CorpusRecorder'
if ($LASTEXITCODE -ne 0) { throw 'Recording the rows failed.' }
foreach ($file in Get-ChildItem $corpus -Filter '*.refused.json' -Recurse) {
    Write-Output "refused: $($file.Directory.Name)/$($file.BaseName -replace '\.refused$', '').sql $((Get-Content $file.FullName -Raw) -replace '\s+', ' ')"
}
$statements = @(Get-ChildItem $corpus -Filter '*.sql' -Recurse)
$rows = @(Get-ChildItem $corpus -Filter '*.rows.json' -Recurse)
Write-Output "recorded $($statements.Count) statements into corpus/excel: $($rows.Count) with their rows, $($statements.Count - $rows.Count) as refused"

# Records the Excel corpus (design 92 §7): runs the M tests through PQTest with the ODBC diagnostics channel,
# keeps the outputs PQTest writes beside each query (.pqout, the result; .diagnostics, the SQL Power Query
# sent), copies each statement into corpus/excel as a .sql file, and records its rows through the ODBC driver
# as a .rows.json file beside it. Every other test run then replays those statements through the endpoint.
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
$corpus = Join-Path $root 'corpus/excel'

# A fresh recording: the outputs of the last one would otherwise be compared rather than written. The
# refusals the ODBC tests recorded earlier in the job are theirs, and stay.
Get-ChildItem $tests -Include '*.pqout', '*.diagnostics' -Recurse | Remove-Item
Get-ChildItem $corpus -Directory | Where-Object Name -ne 'refusals' | Remove-Item -Recurse

# PQTest's folder for intermediate results, which also takes what it printed: made here, since nothing else has.
New-Item -ItemType Directory -Force -Path $Results | Out-Null
# What this version of PQTest takes, for the job's log: its options have changed between versions, and
# 2.160.2 refused the documented -dc on the command line.
& $PQTest run-compare --help

# The run's settings go in a file, the one form the documentation gives for every option.
$settings = Join-Path $Results 'record.settings.json'
@{
    ExtensionPaths = @("$Extension")
    QueryFilePath = "$tests"
    DiagnosticChannels = @('Odbc')
    IntermediateTestResultsFolder = "$Results"
    PersistIntermediateTestResults = $true
} | ConvertTo-Json | Set-Content -Path $settings
& $PQTest run-compare -sf $settings -p | Tee-Object -FilePath (Join-Path $Results 'record.json')
if ($LASTEXITCODE -ne 0) { Write-Output "::warning::PQTest exited $LASTEXITCODE while recording; read record.json" }

# PQTest writes the outputs of a first run beside the queries; its intermediate folder holds them too.
$found = @(Get-ChildItem $tests -Filter '*.diagnostics')
if ($found.Count -eq 0) { $found = @(Get-ChildItem $Results -Filter '*.diagnostics' -Recurse) }
if ($found.Count -eq 0) { throw 'PQTest wrote no ODBC diagnostics: no statement was recorded.' }
foreach ($diagnostics in $found) {
    $name = $diagnostics.Name -replace '^ChalkQLTest\.', '' -replace '\.query\..*$', ''
    $folder = New-Item -ItemType Directory -Force -Path (Join-Path $corpus $name)
    $n = 0
    foreach ($event in (Get-Content $diagnostics.FullName -Raw | ConvertFrom-Json)) {
        if (-not $event.Command) { continue }
        $n++
        Set-Content -Path (Join-Path $folder ('{0:D2}.sql' -f $n)) -Value $event.Command -NoNewline
    }
}

# The rows of each statement, through the driver.
$env:CHALK_FLIGHTSQL_RECORD = '1'
dotnet test (Join-Path $root 'dotnet/tests/Chalk.FlightSql.Windows.Tests') -c Release --no-build --filter 'FullyQualifiedName~CorpusRecorder'
if ($LASTEXITCODE -ne 0) { throw 'Recording the rows failed.' }
Write-Output "recorded $((Get-ChildItem $corpus -Filter '*.sql' -Recurse).Count) statements into corpus/excel"

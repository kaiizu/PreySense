<#
.SYNOPSIS
    Runs the tests once and keeps the results, so a failure never needs a second run just to see what failed.
.DESCRIPTION
    Pick -Filter while working and -Full once at the end of a task. Results go to TestResults\last.trx; failed tests
    are listed with their message and first stack line. A run with no test activity for 90 seconds is stopped.
    The compiler server is shared during the run and shut down afterwards, so nothing stays resident.
.EXAMPLE
    .\test_tools\Test.ps1 -Filter GpuDisplayStateTests
    .\test_tools\Test.ps1 -Filter GpuDisplayStateTests -NoBuild    # rerun without source changes
    .\test_tools\Test.ps1 -Full
#>
param(
    [string]$Filter,
    [switch]$Full,
    [switch]$NoBuild,
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
if ([bool]$Filter -eq [bool]$Full) { throw 'Choose either -Filter <expression> or -Full.' }

$root = Split-Path -Parent $PSScriptRoot
$results = Join-Path $root 'TestResults'
$trx = Join-Path $results 'last.trx'
if (Test-Path -LiteralPath $trx) { Remove-Item -LiteralPath $trx -Force }

$arguments = @(
    'test', (Join-Path $root 'PreySense.Tests\PreySense.Tests.csproj'), '-c', $Configuration, '--nologo',
    '--logger', 'trx;LogFileName=last.trx', '--results-directory', $results,
    '--blame-hang', '--blame-hang-timeout', '90s', '--blame-hang-dump-type', 'none'
)
if ($Filter) { $arguments += '--filter', $Filter }
if ($NoBuild) { $arguments += '--no-build' } else { $arguments += '-nodeReuse:false' }

try {
    & dotnet @arguments
    $exitCode = $LASTEXITCODE
}
finally {
    if (-not $NoBuild) { dotnet build-server shutdown | Out-Null }
}

if (Test-Path -LiteralPath $trx) {
    [xml]$run = Get-Content -LiteralPath $trx -Raw -Encoding UTF8
    $counters = $run.TestRun.ResultSummary.Counters
    # Filters that match nothing pass silently in dotnet test.
    if ([int]$counters.total -eq 0 -and $exitCode -eq 0) {
        Write-Host 'No test matched.' -ForegroundColor Red
        $exitCode = 1
    }
    elseif ($exitCode -ne 0 -and [int]$counters.failed -eq 0) {
        Write-Host 'The run was stopped before it finished; the Sequence file listed above names the test that hung.' -ForegroundColor Red
    }
    foreach ($test in @($run.TestRun.Results.UnitTestResult | Where-Object outcome -eq 'Failed')) {
        $failure = $test.Output.ErrorInfo
        Write-Host "FAILED $($test.testName)" -ForegroundColor Red
        Write-Host "  $(([string]$failure.Message).Trim())"
        Write-Host "  $((([string]$failure.StackTrace).Trim() -split "`n")[0].Trim())"
    }
    Write-Host "Passed $($counters.passed), failed $($counters.failed), total $($counters.total). Details: $trx"
}
elseif ($exitCode -eq 0) { $exitCode = 1 }
exit $exitCode
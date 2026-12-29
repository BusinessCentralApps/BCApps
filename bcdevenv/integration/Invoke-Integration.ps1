param(
    [string] $Version = '30.0.59099.0'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$bc = Join-Path $root 'bcdevenv\src\BcDevEnv.Cli\bin\Release\net10.0\win-x64\bcdevenv.exe'
$fixtures = Join-Path $PSScriptRoot 'fixtures'
$results = Join-Path $root 'TestResults'
New-Item -ItemType Directory -Force -Path $results | Out-Null
$env:BCDEVENV_PASSWORD = "$([guid]::NewGuid().ToString('N'))!aA7"

function Invoke-BcJson {
    param([Parameter(ValueFromRemainingArguments)][string[]] $Arguments)
    $json = & $bc @Arguments --output json
    if ($LASTEXITCODE -ne 0) { throw "bcdevenv $($Arguments -join ' ') failed (exit $LASTEXITCODE)." }
    return ($json -join "`n" | ConvertFrom-Json)
}

$emptyTag = 'bcdevenv-integration:empty'
$appsTag = 'bcdevenv-integration:apps'
$imageArguments = @('image', 'build', '--version', $Version, '--country', 'w1', '--isolation', 'process')
if ($env:BCDEVENV_LICENSE) { $imageArguments += @('--license', $env:BCDEVENV_LICENSE) }
$emptyImage = Invoke-BcJson @imageArguments --tag $emptyTag --apps none
if ($emptyImage.apps.Count -ne 0) { throw 'An empty image must contain no apps.' }
$emptyContainer = Invoke-BcJson container create --image $emptyTag --name bcdevenv-empty --auth UserPassword --isolation process
if ($emptyContainer.authentication -ne 'UserPassword') { throw 'Container auth must default to UserPassword.' }
$installed = @(Invoke-BcJson app list --container bcdevenv-empty)
if ($installed.Count -ne 0) { throw 'Empty platform image unexpectedly contains installed apps.' }
& $bc container stop bcdevenv-empty
if ($LASTEXITCODE -ne 0) { throw 'Could not stop the empty container.' }

$appsImage = Invoke-BcJson @imageArguments --tag $appsTag --apps all
if ($appsImage.apps.Count -eq 0) { throw '--apps all did not install Microsoft apps.' }
$container = Invoke-BcJson container create --image $appsTag --name bcdevenv-integration --auth UserPassword --isolation process
$container | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $results 'container.json')

# Fixture compilation is independent of provisioning; test run owns the companion.
$compiler = & (Join-Path $root 'build\scripts\Install-AlCompiler.ps1') -PackagesDirectory (Join-Path $root 'build\.altools')
$compiler = @($compiler)[-1]
$symbols = Join-Path $results 'symbols'
New-Item -ItemType Directory -Force -Path $symbols | Out-Null
$system = Get-ChildItem -LiteralPath $env:BCDEVENV_CACHE -Recurse -File -Filter '*.app' |
    Where-Object { $_.Name -match '(^System\.app$|Microsoft_System_)' } | Select-Object -First 1
if (-not $system) { throw 'Platform System symbol package is missing from the artifact cache.' }
Copy-Item -LiteralPath $system.FullName -Destination $symbols -Force
$appPath = Join-Path $results 'sample.app'
$testPath = Join-Path $results 'tests.app'
& $compiler "/project:$(Join-Path $fixtures 'app')" "/packagecachepath:$symbols" "/out:$appPath"
if ($LASTEXITCODE -ne 0) { throw 'Sample app compilation failed.' }
Copy-Item -LiteralPath $appPath -Destination $symbols -Force
& $compiler "/project:$(Join-Path $fixtures 'tests')" "/packagecachepath:$symbols" "/out:$testPath"
if ($LASTEXITCODE -ne 0) { throw 'Test app compilation failed.' }

# Deliberately reverse dependency order: the CLI must reorder before publishing.
$published = Invoke-BcJson app publish $testPath $appPath --container bcdevenv-integration
if (@($published.apps | Where-Object status -eq 'installed').Count -ne 2) { throw 'Sample apps were not installed.' }
$skipped = Invoke-BcJson app publish $appPath $testPath --container bcdevenv-integration
if (@($skipped.apps | Where-Object status -eq 'skipped').Count -ne 2) { throw 'Repeat publishing must be idempotent.' }

$testArguments = @('test', 'run', '--container', 'bcdevenv-integration', '--app', $testPath,
    '--company', 'Integration', '--batch-size', '1', '--timeout', '30m')
$toleratedReport = Join-Path $results 'tolerated.xml'
$summary = Invoke-BcJson @testArguments --method Passed --method Disabled --method DeliberatelyUnstable `
    --disabled-tests (Join-Path $fixtures 'disabled.json') --unstable-tests (Join-Path $fixtures 'unstable.json') `
    --unstable-retries 1 --results $toleratedReport
if ($summary.failed -ne 0 -or $summary.tolerated -ne 1 -or $summary.disabled -ne 1 -or $summary.passed -ne 1) {
    throw "Unexpected disabled/unstable summary: $($summary | ConvertTo-Json -Depth 10)"
}
$summary | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $results 'tolerated.json')
[xml]$report = Get-Content -LiteralPath $toleratedReport -Raw
if (-not $report.SelectSingleNode("//testcase[@name='Disabled']/skipped")) { throw 'Disabled test is not skipped in JUnit.' }
if (-not $report.SelectSingleNode("//testcase[@name='DeliberatelyUnstable (tolerated)']/skipped")) {
    throw 'Unstable failure is not tolerated in JUnit.'
}
& $bc @testArguments --method DeliberatelyFail --results (Join-Path $results 'failed.xml') --output json
if ($LASTEXITCODE -ne 3) { throw 'Unlisted failure must return 3.' }
& $bc @testArguments --method DeliberatelyFail --allow-failures --results (Join-Path $results 'allowed.xml') --output json
if ($LASTEXITCODE -ne 0) { throw '--allow-failures must return 0 for a test failure.' }
Write-Host 'All four CLI capabilities, disabled exclusion, unstable tolerance, idempotency and exit codes verified.'

param(
    [string] $Version = '30.0.59099.0',
    [string] $PublicVersion = '29.2.59433.60533',
    [ValidateSet('All', 'Container', 'Tests', 'PublicApps')]
    [string] $Phase = 'All'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$bc = Join-Path $root 'bcdevenv\src\BcDevEnv.Cli\bin\Release\net10.0\win-x64\bcdevenv.exe'
$fixtures = Join-Path $PSScriptRoot 'fixtures'
$results = Join-Path $root 'TestResults'
New-Item -ItemType Directory -Force -Path $results | Out-Null
if (-not $env:BCDEVENV_PASSWORD) {
    if ($Phase -eq 'Tests') { throw 'The Tests phase requires the password used by the Container phase.' }
    $env:BCDEVENV_PASSWORD = "$([guid]::NewGuid().ToString('N'))!aA7"
}

function Invoke-BcJson {
    param([Parameter(ValueFromRemainingArguments)][string[]] $Arguments)
    $json = & $bc @Arguments --output json
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        $output = $json -join "`n"
        if ($env:BCDEVENV_PASSWORD) {
            $password = $env:BCDEVENV_PASSWORD
            foreach ($secret in @($password, [Uri]::EscapeDataString($password), (ConvertTo-Json $password -Compress).Trim('"'))) {
                $output = $output.Replace($secret, '[REDACTED]')
            }
        }
        if ($output.Length -gt 32768) { $output = $output.Substring(0, 32768) + "`n[truncated]" }
        $output | Set-Content (Join-Path $results 'command-failure.json')
        throw "bcdevenv $($Arguments -join ' ') failed (exit $exitCode). Captured output:`n$output"
    }
    return ($json -join "`n" | ConvertFrom-Json)
}

function Confirm-DevAdminAccess {
    param([string] $DevEndpointUrl, [string] $Username)
    $password = ConvertTo-SecureString $env:BCDEVENV_PASSWORD -AsPlainText -Force
    $credential = [PSCredential]::new($Username, $password)
    $uri = "$($DevEndpointUrl.TrimEnd('/'))/packages?publisher=BcDevEnv&appName=PermissionProbe&versionText=1.0.0.0"
    $response = Invoke-WebRequest -Uri $uri -Authentication Basic -Credential $credential `
        -AllowUnencryptedAuthentication -SkipHttpErrorCheck -NoProxy -TimeoutSec 30
    $body = [string] $response.Content
    foreach ($secret in @($env:BCDEVENV_PASSWORD, [Uri]::EscapeDataString($env:BCDEVENV_PASSWORD),
            (ConvertTo-Json $env:BCDEVENV_PASSWORD -Compress).Trim('"'),
            [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("${Username}:$env:BCDEVENV_PASSWORD")))) {
        $body = $body.Replace($secret, '[REDACTED]')
    }
    if ($body.Length -gt 2048) { $body = $body.Substring(0, 2048) }
    $evidence = @{
        url = $uri
        statusCode = [int] $response.StatusCode
        server = [string] $response.Headers['Server']
        response = $body
    }
    $evidence | ConvertTo-Json | Set-Content (Join-Path $results 'authenticated-dev-probe.json')
    if ($response.StatusCode -ne 404 -or $body -notmatch 'No published package matches the provided arguments') {
        throw "Administrator DEV access after permission restoration failed: $($evidence | ConvertTo-Json -Compress)"
    }
    Write-Host 'Authenticated DEV access after permission restoration passed.'
}

$emptyTag = 'bcdevenv-integration:empty'
$appsTag = 'bcdevenv-integration:public-apps'

if ($Phase -in @('All', 'Container')) {
    $imageArguments = @('image', 'build', '--version', $Version, '--country', 'w1', '--isolation', 'process')
    if ($env:BCDEVENV_LICENSE) { $imageArguments += @('--license', $env:BCDEVENV_LICENSE) }
    $emptyImage = Invoke-BcJson @imageArguments --tag $emptyTag --apps none
    if ($emptyImage.apps.Count -ne 0) { throw 'An empty image must contain no apps.' }
    $emptyImage | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $results 'empty-image.json')
    $emptyContainer = Invoke-BcJson container create --image $emptyTag --name bcdevenv-empty --auth UserPassword --isolation process
    if ($emptyContainer.authentication -ne 'UserPassword') { throw 'Container auth must default to UserPassword.' }
    $installed = @(Invoke-BcJson app list --container bcdevenv-empty)
    if ($installed.Count -ne 0) { throw 'Empty platform image unexpectedly contains installed apps.' }
    & $bc container stop bcdevenv-empty
    if ($LASTEXITCODE -ne 0) { throw 'Could not stop the empty container.' }

    $container = Invoke-BcJson container create --image $emptyTag --name bcdevenv-integration --auth UserPassword --isolation process
    $container | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $results 'container.json')
}

if ($Phase -in @('All', 'Tests')) {
    # Fixture compilation is independent of provisioning; test run owns the companion.
    $compiler = & (Join-Path $root 'build\scripts\Install-AlCompiler.ps1') -PackagesDirectory (Join-Path $root 'build\.altools')
    $compiler = @($compiler)[-1]
    $symbols = Join-Path $results 'symbols'
    New-Item -ItemType Directory -Force -Path $symbols | Out-Null
    $system = Get-ChildItem -LiteralPath $env:BCDEVENV_CACHE -Recurse -File -Filter '*.app' |
        Where-Object { $_.Name -match '(^System\.app$|Microsoft_System_)' } | Select-Object -First 1
    if (-not $system) { throw 'Platform System symbol package is missing from the artifact cache.' }
    Copy-Item -LiteralPath $system.FullName -Destination $symbols -Force
    $service = Get-ChildItem -LiteralPath $env:BCDEVENV_CACHE -Recurse -File -Filter 'Microsoft.Dynamics.Nav.Server.exe' |
        Select-Object -First 1
    if (-not $service) { throw 'Platform service binaries are missing from the artifact cache.' }
    $mock = Get-ChildItem -LiteralPath $env:BCDEVENV_CACHE -Recurse -File -Filter 'MockTest.dll' | Select-Object -First 1
    $platformOutput = Join-Path $results 'platform-apps'
    $compileArguments = @{
        AlcPath = $compiler
        SymbolsDir = $symbols
        ServiceDir = $service.DirectoryName
        OutputDir = $platformOutput
    }
    if ($mock) { $compileArguments.MockAssembliesDir = $mock.DirectoryName }
    & (Join-Path $root 'build\scripts\Build-Apps.ps1') @compileArguments
    $install = Join-Path $results 'install'
    New-Item -ItemType Directory -Force -Path $install | Out-Null
    Get-ChildItem -LiteralPath $platformOutput -Recurse -File -Filter '*.app' |
        Where-Object Name -NotLike '*BcDevEnv Test Runner*' |
        Copy-Item -Destination $install -Force
    $platformPublished = Invoke-BcJson app publish $install --container bcdevenv-integration
    if (@($platformPublished.apps | Where-Object status -eq 'installed').Count -eq 0) {
        throw 'The source-built Microsoft platform/test apps were not installed.'
    }
    $platformPublished | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $results 'platform-published.json')
    $container = Get-Content (Join-Path $results 'container.json') -Raw | ConvertFrom-Json
    Confirm-DevAdminAccess -DevEndpointUrl $container.devEndpointUrl -Username $container.username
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
}

if ($Phase -in @('All', 'PublicApps')) {
    # This case intentionally uses a separate publicly available exact-version
    # application artifact; insider platform builds do not imply matching MS apps.
    $publicPlatform = "https://bcartifacts-exdbf9fwegejdqak.b02.azurefd.net/sandbox/$PublicVersion/platform"
    $publicArguments = @('image', 'build', '--artifact-url', $publicPlatform, '--version', $PublicVersion,
        '--country', 'w1', '--apps', 'System Application', '--tag', $appsTag, '--isolation', 'process')
    $appsImage = Invoke-BcJson @publicArguments
    if ($appsImage.apps.Count -eq 0) { throw '--apps selection did not install Microsoft apps.' }
    Invoke-BcJson container create --image $appsTag --name bcdevenv-public --auth UserPassword --isolation process | Out-Null
    $publicApps = @(Invoke-BcJson app list --container bcdevenv-public)
    if ($publicApps.Count -eq 0 -or -not @($publicApps | Where-Object publisher -eq 'Microsoft').Count) {
        throw 'The public sandbox image has no installed Microsoft apps.'
    }
    $publicApps | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $results 'public-apps.json')
}

Write-Host "Integration phase '$Phase' passed."

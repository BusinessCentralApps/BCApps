param([Parameter(Mandatory)] [string] $Project)

$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot\..\..\..\build\scripts\BcDevEnvActions.psm1" -Force -DisableNameChecking
$context = Get-BcDevEnvContext $Project
if (-not $context.RunTests) { Write-Host 'doNotRunTests: tests are disabled for this project.'; exit 0 }
$apps = @(Get-Content (Join-Path $env:BCDEVENV_WORK 'apps.json') -Raw | ConvertFrom-Json)
$selected = @(Get-BcDevEnvTestAppSelection -InstalledApps $apps -ProjectPath $context.ProjectPath -Plan $context)
if (-not $selected.Count) { Write-Host 'No test apps selected for this project and bucket.'; exit 0 }
$disabled = @(Get-BcDevEnvDisabledTestsRoots $context.Root)
$unstable = @(Receive-BcDevEnvUnstableTests (Join-Path $env:BCDEVENV_WORK 'unstable'))
Remove-Item Env:GH_TOKEN -ErrorAction SilentlyContinue
$localLists = @(Get-BcDevEnvSetting $context.Settings bcdevenvUnstableTests @())
$defaultList = Join-Path $context.Root 'src\UnstableTests\unstable-tests.json'
if (Test-Path $defaultList -PathType Leaf) { $unstable += $defaultList }
foreach ($list in $localLists) {
    $path = Join-Path $context.Root $list
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Configured unstable tests list '$path' is missing." }
    $unstable += $path
}
$arguments = Get-BcDevEnvTestArguments -Context $context -Container $env:BCDEVENV_CONTAINER -Apps $selected -DisabledRoots $disabled -UnstableLists $unstable
$result = Invoke-BcDevEnvCli -Arguments $arguments -AllowedExitCodes @(0, 3)
$result.Result | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $env:BCDEVENV_WORK 'tests.json') -Encoding utf8
Write-Host "Tests: $($result.Result.passed) passed, $($result.Result.failed) failed, $($result.Result.tolerated) tolerated, $($result.Result.disabled) disabled."
exit $result.ExitCode

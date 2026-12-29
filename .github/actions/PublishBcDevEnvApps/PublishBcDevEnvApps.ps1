param(
    [Parameter(Mandatory)] [string] $Project,
    [string] $InstallAppsJson = '',
    [string] $InstallTestAppsJson = ''
)

$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot\..\..\..\build\scripts\BcDevEnvActions.psm1" -Force -DisableNameChecking
$context = Get-BcDevEnvContext $Project
$apps = @(Get-BcDevEnvInstallSet $context.ProjectPath $InstallAppsJson $InstallTestAppsJson)
if (-not $apps.Count) { throw 'No compiled or dependency apps were supplied for publishing.' }
$publishFolder = Join-Path $env:BCDEVENV_WORK 'publish'
New-Item $publishFolder -ItemType Directory -Force | Out-Null
$index = 0
foreach ($app in $apps) {
    $index++
    $path = Join-Path $publishFolder "$index.app"
    Copy-Item -LiteralPath $app.Path -Destination $path
    $app.Path = $path
}
$apps | ConvertTo-Json -Depth 10 -AsArray | Set-Content (Join-Path $env:BCDEVENV_WORK 'apps.json') -Encoding utf8
$arguments = @('app', 'publish', $publishFolder, '--container', $env:BCDEVENV_CONTAINER, '--username', 'admin')
$published = Invoke-BcDevEnvCli $arguments
Write-Host "Published/installed $(@($published.Result.apps).Count) apps."

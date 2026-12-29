param([Parameter(Mandatory)] [string] $Project)

$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot\..\..\..\build\scripts\BcDevEnvActions.psm1" -Force -DisableNameChecking
$context = Get-BcDevEnvContext $Project
$version = (Get-Content (Join-Path $context.Root 'build\Packages.json') -Raw | ConvertFrom-Json).BCPlatform.Version
$image = Invoke-BcDevEnvCli @('image', 'build', '--version', $version, '--country', $context.Country,
    '--apps', 'none', '--tag', $env:BCDEVENV_IMAGE, '--isolation', 'process')
Write-Host "Built empty-database image $($image.Result.image)."
$container = Invoke-BcDevEnvCli @('container', 'create', '--image', $env:BCDEVENV_IMAGE,
    '--name', $env:BCDEVENV_CONTAINER, '--auth', 'UserPassword', '--username', 'admin',
    '--memory', [string](Get-BcDevEnvSetting $context.Settings memoryLimit '16G'), '--isolation', 'process')
Write-Host "Healthy Business Central container: $($container.Result.name)"

param([Parameter(Mandatory)] [string] $Project)

$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot\..\..\..\build\scripts\BcDevEnvActions.psm1" -Force -DisableNameChecking
$context = Get-BcDevEnvContext $Project
$version = (Get-Content (Join-Path $context.Root 'build\Packages.json') -Raw | ConvertFrom-Json).BCPlatform.Version
# The BCPlatform build has no application artifact of its own, so the empty database gets the
# CRONUS license of the application artifact AL-Go resolved (DetermineArtifactUrl), as AL-Go does.
if ("$env:artifact" -notmatch '^https://') {
    throw 'DetermineArtifactUrl did not resolve the AL-Go application artifact that supplies the CRONUS license.'
}
Wait-BcDevEnvDocker
$licenseFolder = Join-Path ([IO.Path]::GetTempPath()) "bcdevenv-license-$([guid]::NewGuid().ToString('N'))"
try {
    $license = Save-BcDevEnvArtifactLicense -ArtifactUrl $env:artifact -Destination $licenseFolder
    $image = Invoke-BcDevEnvCli (@('image', 'build', '--version', $version, '--country', $context.Country,
        '--apps', 'none', '--license', $license, '--tag', $env:BCDEVENV_IMAGE, '--isolation', 'process') +
        (Get-BcDevEnvImageServerSettingArguments $context.Settings))
}
finally {
    Remove-Item -LiteralPath $licenseFolder -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host "Built empty-database image $($image.Result.image)."
$container = Invoke-BcDevEnvCli @('container', 'create', '--image', $env:BCDEVENV_IMAGE,
    '--name', $env:BCDEVENV_CONTAINER, '--auth', 'UserPassword', '--username', 'admin',
    '--memory', [string](Get-BcDevEnvSetting $context.Settings memoryLimit '16G'), '--isolation', 'process')
Write-Host "Healthy Business Central container: $($container.Result.name)"
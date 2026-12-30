param([Parameter(Mandatory)] [string] $Project, [string] $BuildMode = 'Default')

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Import-Module "$PSScriptRoot\..\..\..\build\scripts\BcDevEnvActions.psm1" -Force -DisableNameChecking
$context = Get-BcDevEnvContext $Project
if ($context.Skip) {
    Add-Content $env:GITHUB_OUTPUT 'enabled=false'
    Write-Host 'doNotPublishApps: CompileApps output is retained; no container, publishing or tests.'
    exit 0
}

$key = "$Project|$BuildMode|$env:GITHUB_RUN_ID|$env:GITHUB_RUN_ATTEMPT"
$hash = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($key))).Substring(0, 16).ToLowerInvariant()
$work = Join-Path $env:RUNNER_TEMP "bcdevenv-$hash"
New-Item $work -ItemType Directory -Force | Out-Null
$output = Join-Path $work 'cli'
& dotnet publish (Join-Path $context.Root 'bcdevenv\src\BcDevEnv.Cli\BcDevEnv.Cli.csproj') -c Release -o $output --nologo
if ($LASTEXITCODE) { throw "Building bcdevenv failed (exit $LASTEXITCODE)." }
$cli = Join-Path $output 'bcdevenv.dll'
if (-not (Test-Path $cli -PathType Leaf)) { throw "CLI assembly not found: $cli" }

$version = [string](Get-BcDevEnvSetting $context.Settings bcdevenvAlToolVersion '30.0.44.47290-beta')
if ($version -notmatch '^\d+\.\d+\.\d+\.\d+(-[a-z0-9.-]+)?$') { throw "Invalid AL tool version '$version'." }
$id = 'microsoft.dynamics.businesscentral.development.tools'
$package = Join-Path $work 'altool.zip'
Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/$id/$version/$id.$version.nupkg" -OutFile $package
$tools = Join-Path $work 'altool'
Expand-Archive $package $tools
$altool = Join-Path (Find-BcDevEnvAlToolFolder $tools) 'altool.dll'
$password = 'aA1!' + [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
Write-Host "::add-mask::$password"
Add-Content -Encoding utf8 $env:GITHUB_ENV @(
    "BCDEVENV_CLI=$cli",
    "BCDEVENV_ALTOOL=$altool",
    "BCDEVENV_WORK=$work",
    "BCDEVENV_CONTAINER=bcdev-$hash",
    "BCDEVENV_IMAGE=bcdevenv:ci-$hash",
    "BCDEVENV_PASSWORD=$password",
    'BCDEVENV_USERNAME=admin'
)
Add-Content $env:GITHUB_OUTPUT 'enabled=true'

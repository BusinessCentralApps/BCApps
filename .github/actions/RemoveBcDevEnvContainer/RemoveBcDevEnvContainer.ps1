$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot\..\..\..\build\scripts\BcDevEnvActions.psm1" -Force -DisableNameChecking
$errors = @()
foreach ($resource in @(
    @{ Kind = 'container'; Name = $env:BCDEVENV_CONTAINER },
    @{ Kind = 'image'; Name = $env:BCDEVENV_IMAGE }
)) {
    if (-not $resource.Name) { continue }
    try {
        $null = Invoke-BcDevEnvCli @($resource.Kind, 'remove', $resource.Name, '--force')
    }
    catch {
        Write-Host "::warning::Could not remove $($resource.Kind) '$($resource.Name)': $($_.Exception.Message)"
        $errors += $_
    }
}
if ($errors.Count) { throw "Cleanup failed for $($errors.Count) resource(s)." }

param(
    [string] $Root = 'C:\bc\WebClient',
    [string] $Instance = 'BC',
    [ValidateSet('Windows', 'UserPassword', 'NavUserPassword')] [string] $Authentication = 'UserPassword'
)
$ErrorActionPreference = 'Stop'
function Initialize-NativeWindowsPowerShellModules {
    if ($PSVersionTable.PSEdition -eq 'Desktop') {
        $env:PSModulePath = [System.IO.Path]::Combine($PSHOME, 'Modules')
        Import-Module Microsoft.PowerShell.Security, Microsoft.PowerShell.Diagnostics -ErrorAction Stop
    }
}
Initialize-NativeWindowsPowerShellModules

function Initialize-WebClientContent([string] $Directory) {
    $identity = [System.Security.Principal.SecurityIdentifier]::new('S-1-5-20')
    $rights = [System.Security.AccessControl.FileSystemRights]::Modify
    $inheritance = [System.Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    foreach ($relative in 'wwwroot\Resources\ExtractedResources', 'wwwroot\Thumbnails', 'wwwroot\Reports', 'logs') {
        $path = Join-Path $Directory $relative
        New-Item $path -ItemType Directory -Force | Out-Null
        $acl = Get-Acl $path
        $granted = $acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]) |
            Where-Object {
                $_.IdentityReference -eq $identity -and $_.AccessControlType -eq 'Allow' -and
                ($_.FileSystemRights -band $rights) -eq $rights -and
                ($_.InheritanceFlags -band $inheritance) -eq $inheritance -and
                $_.PropagationFlags -eq 'None'
            }
        if (-not $granted) {
            $rule = [System.Security.AccessControl.FileSystemAccessRule]::new(
                $identity, $rights, $inheritance, [System.Security.AccessControl.PropagationFlags]::None,
                [System.Security.AccessControl.AccessControlType]::Allow)
            $acl.AddAccessRule($rule)
            Set-Acl $path $acl
        }
    }
}

function Enable-WebClientStartupLog([string] $ConfigPath) {
    [xml] $configuration = Get-Content $ConfigPath -Raw
    $hostConfiguration = $configuration.SelectSingleNode('//system.webServer/aspNetCore')
    if (-not $hostConfiguration) { throw 'Artifact web.config has no ASP.NET Core hosting configuration.' }
    if ($hostConfiguration.GetAttribute('stdoutLogEnabled') -ne 'true' -or
        $hostConfiguration.GetAttribute('stdoutLogFile') -ne '.\logs\stdout') {
        $hostConfiguration.SetAttribute('stdoutLogEnabled', 'true')
        $hostConfiguration.SetAttribute('stdoutLogFile', '.\logs\stdout')
        $configuration.Save($ConfigPath)
    }
}

Import-Module WebAdministration
$assembly = $null
foreach ($name in 'Prod.Client.WebCoreApp.exe', 'Prod.Client.WebCoreApp.dll', 'Microsoft.Dynamics.Nav.Client.Web.dll') {
    $assembly = Get-ChildItem $Root -Filter $name -File -Recurse | Select-Object -First 1
    if ($assembly) { break }
}
if (-not $assembly) { throw 'Business Central web client executable is missing.' }
$directory = $assembly.DirectoryName
$configPath = Join-Path $directory 'web.config'
if (-not (Test-Path $configPath)) {
    [xml] $configuration = '<configuration><system.webServer><handlers><add name="aspNetCore" path="*" verb="*" modules="AspNetCoreModuleV2" resourceType="Unspecified" /></handlers><aspNetCore processPath="" arguments="" hostingModel="OutOfProcess" /></system.webServer></configuration>'
    $hostConfiguration = $configuration.configuration.'system.webServer'.aspNetCore
    if ($assembly.Extension -eq '.exe') {
        $hostConfiguration.processPath = '.\' + $assembly.Name
    } else {
        $hostConfiguration.processPath = 'C:\Program Files\dotnet\dotnet.exe'
        $hostConfiguration.arguments = '.\' + $assembly.Name
    }
    $configuration.Save($configPath)
}
Initialize-WebClientContent $directory
Enable-WebClientStartupLog $configPath

# BC30 still decorates Microsoft.Dynamics.Nav.Client.WebClient's assembly name to this event source.
# Register it as administrator before IIS runs the client as NETWORK SERVICE.
foreach ($source in 'MicrosoftDynamicsNAVClientWebClient', 'MicrosoftDynamicsNAVClientClientService') {
    if (-not [System.Diagnostics.EventLog]::SourceExists($source)) {
        New-EventLog -LogName Application -Source $source
    }
}
if (-not (Test-Path IIS:\AppPools\bcdevenv)) {
    New-WebAppPool -Name bcdevenv | Out-Null
    Set-ItemProperty IIS:\AppPools\bcdevenv -Name managedRuntimeVersion -Value ''
    Set-ItemProperty IIS:\AppPools\bcdevenv -Name processModel.identityType -Value 2
}
$pool = Get-Item IIS:\AppPools\bcdevenv
if (-not $pool.processModel.loadUserProfile) {
    Set-ItemProperty IIS:\AppPools\bcdevenv -Name processModel.loadUserProfile -Value $true
}
if ($pool.enable32BitAppOnWin64) {
    Set-ItemProperty IIS:\AppPools\bcdevenv -Name enable32BitAppOnWin64 -Value $false
}
if (-not (Test-Path IIS:\Sites\bcdevenv)) {
    if (Test-Path 'IIS:\Sites\Default Web Site') { Stop-WebSite 'Default Web Site' }
    $siteRoot = 'C:\inetpub\bcdevenv-root'
    New-Item $siteRoot -ItemType Directory -Force | Out-Null
    New-WebSite -Name bcdevenv -Port 80 -PhysicalPath $siteRoot -ApplicationPool bcdevenv | Out-Null
    New-WebApplication -Site bcdevenv -Name $Instance -PhysicalPath $directory -ApplicationPool bcdevenv | Out-Null
}
$location = "bcdevenv/$Instance"
foreach ($entry in @(
    @{ Name = 'anonymousAuthentication'; Enabled = ($Authentication -ne 'Windows') },
    @{ Name = 'windowsAuthentication'; Enabled = ($Authentication -eq 'Windows') }
)) {
    $filter = 'system.webServer/security/authentication/' + $entry.Name
    $current = Get-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $location -Filter $filter -Name enabled
    if ([Convert]::ToBoolean($current.Value) -ne $entry.Enabled) {
        Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $location -Filter $filter -Name enabled -Value $entry.Enabled
    }
}
Start-Service WAS, W3SVC
if ((Get-WebAppPoolState bcdevenv).Value -ne 'Started') { Start-WebAppPool bcdevenv }
if ((Get-WebSiteState bcdevenv).Value -ne 'Started') { Start-WebSite bcdevenv }

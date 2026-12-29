param(
    [string] $Root = 'C:\bc\WebClient',
    [string] $Instance = 'BC',
    [ValidateSet('Windows', 'UserPassword', 'NavUserPassword')] [string] $Authentication = 'UserPassword'
)
$ErrorActionPreference = 'Stop'
Import-Module WebAdministration
$assembly = Get-ChildItem $Root -Filter Microsoft.Dynamics.Nav.Client.Web.dll -File -Recurse | Select-Object -First 1
if (-not $assembly) { throw 'Business Central web client executable is missing.' }
$directory = $assembly.DirectoryName
$configPath = Join-Path $directory 'web.config'
if (-not (Test-Path $configPath)) {
    '<configuration><system.webServer><handlers><add name="aspNetCore" path="*" verb="*" modules="AspNetCoreModuleV2" resourceType="Unspecified" /></handlers><aspNetCore processPath="dotnet" arguments=".\Microsoft.Dynamics.Nav.Client.Web.dll" hostingModel="inprocess" /></system.webServer></configuration>' | Set-Content $configPath
}
if (-not (Test-Path IIS:\AppPools\bcdevenv)) {
    New-WebAppPool -Name bcdevenv | Out-Null
    Set-ItemProperty IIS:\AppPools\bcdevenv -Name managedRuntimeVersion -Value ''
    Set-ItemProperty IIS:\AppPools\bcdevenv -Name processModel.identityType -Value 2
}
if (-not (Test-Path IIS:\Sites\bcdevenv)) {
    if (Test-Path 'IIS:\Sites\Default Web Site') { Stop-WebSite 'Default Web Site' }
    $siteRoot = 'C:\inetpub\bcdevenv-root'
    New-Item $siteRoot -ItemType Directory -Force | Out-Null
    New-WebSite -Name bcdevenv -Port 80 -PhysicalPath $siteRoot -ApplicationPool bcdevenv | Out-Null
    New-WebApplication -Site bcdevenv -Name $Instance -PhysicalPath $directory -ApplicationPool bcdevenv | Out-Null
}
$location = "bcdevenv/$Instance"
Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $location `
    -Filter system.webServer/security/authentication/anonymousAuthentication -Name enabled -Value ($Authentication -ne 'Windows')
Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $location `
    -Filter system.webServer/security/authentication/windowsAuthentication -Name enabled -Value ($Authentication -eq 'Windows')
Start-Service WAS, W3SVC
if ((Get-WebAppPoolState bcdevenv).Value -ne 'Started') { Start-WebAppPool bcdevenv }
if ((Get-WebSiteState bcdevenv).Value -ne 'Started') { Start-WebSite bcdevenv }

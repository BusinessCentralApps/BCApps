param([switch] $ServicesOnly, [switch] $WebOnly)
$ErrorActionPreference = 'Stop'
function Initialize-NativeWindowsPowerShellModules {
    if ($PSVersionTable.PSEdition -eq 'Desktop') {
        $env:PSModulePath = [System.IO.Path]::Combine($PSHOME, 'Modules')
        Import-Module Microsoft.PowerShell.Security, Microsoft.PowerShell.Diagnostics -ErrorAction Stop
    }
}
Initialize-NativeWindowsPowerShellModules

function Get-HttpFailureDetails($Response) {
    try {
        $reader = [System.IO.StreamReader]::new($Response.GetResponseStream())
        try {
            $buffer = New-Object char[] 16384
            $count = $reader.ReadBlock($buffer, 0, $buffer.Length)
            $body = [string]::new($buffer, 0, $count)
        } finally { $reader.Dispose() }
        $text = $body -replace '(?is)<(style|script)\b[^>]*>.*?</\1>', ' '
        $text = [System.Net.WebUtility]::HtmlDecode(($text -replace '<[^>]+>', ' '))
        $text = ($text -replace '\s+', ' ').Trim()
        return $text.Substring(0, [Math]::Min(1200, $text.Length))
    } catch { return 'HTTP error response body unavailable' }
}

function Get-DeveloperHttpDetails($Response, [bool] $ReadBody = $true) {
    $buffer = New-Object byte[] 2048
    $count = 0
    $body = ''
    try {
        $stream = $Response.GetResponseStream()
        while ($ReadBody -and $count -lt $buffer.Length) {
            $read = $stream.Read($buffer, $count, $buffer.Length - $count)
            if ($read -eq 0) { break }
            $count += $read
        }
        $body = [System.Text.Encoding]::UTF8.GetString($buffer, 0, $count)
    } catch { $body = 'HTTP response body unavailable' }
    $body = $body -replace '(?is)<(style|script)\b[^>]*>.*?</\1>', ' '
    $body = [System.Net.WebUtility]::HtmlDecode(($body -replace '<[^>]+>', ' '))
    $body = ($body -replace '\s+', ' ').Trim()
    $body = $body -replace '(?i)("?(?:password|pwd|access_token|refresh_token)"?\s*[:=]\s*)("[^"]*"|[^ ,;]+)', '$1<redacted>'
    return @{ Body = $body; Bytes = $count; Server = [string] $Response.Headers['Server'] }
}

function Test-HttpEndpoint([string] $Component, [string] $Uri, [switch] $Developer) {
    for ($redirect = 0; $redirect -lt 8; $redirect++) {
        $request = [System.Net.HttpWebRequest]::Create($Uri)
        $request.Method = 'GET'
        $request.Timeout = 5000
        $request.ReadWriteTimeout = 5000
        $request.AllowAutoRedirect = $false
        try { $response = $request.GetResponse() }
        catch [System.Net.WebException] {
            $response = $_.Exception.Response
            if (-not $response) {
                $target = if ($Developer) { $Uri } else { ([System.Uri] $Uri).GetLeftPart([System.UriPartial]::Path) }
                throw "$Component transport failed: $($_.Exception.Status); target=$target; redirects=$redirect"
            }
        }
        try {
            $status = [int] $response.StatusCode
            if ($status -in 301, 302, 303, 307, 308) {
                $location = $response.Headers['Location']
                if (-not $location) { throw "$Component returned HTTP $status without a redirect target" }
                $Uri = ([System.Uri]::new([System.Uri] $Uri, $location)).AbsoluteUri
                continue
            }
            if ($Developer) {
                $details = Get-DeveloperHttpDetails $response ($status -ge 400)
                $httpSys = $details.Server -match '(?i)Microsoft-HTTPAPI'
                $origin = if ($httpSys) { 'HTTP.sys' } else { 'unconfirmed' }
                # A valid symbols lookup can be absent in an empty app database.
                # Unlike HTTP.sys's generic 404, this is BC's package-handler response.
                $missingPackage = $status -eq 404 -and
                    $details.Body -match 'No published package matches the provided arguments'
                if ($missingPackage) { $origin = 'BC package handler' }
                $diagnostic = "url=$Uri; Server=$($details.Server); origin=$origin; bodyBytes=$($details.Bytes) (max 2048); body=$($details.Body)"
                if (($status -notin 200, 204, 401, 403 -or ($httpSys -and $status -eq 403)) -and -not $missingPackage) {
                    throw "$Component returned HTTP $status; $diagnostic"
                }
                Write-Output "$Component HTTP $status; $diagnostic"
                return
            }
            if ($status -notin 200, 204, 401, 403, 405) {
                $details = Get-HttpFailureDetails $response
                throw "$Component returned HTTP $status; $details"
            }
            Write-Output "$Component HTTP $status"
            return
        } finally { $response.Close() }
    }
    throw "$Component exceeded the HTTP redirect limit"
}

function Test-DeveloperEndpoint([int] $Port = 7049, [string] $Instance = 'BC') {
    $instancePath = [System.Uri]::EscapeDataString($Instance)
    Test-HttpEndpoint 'developer endpoint' "http://localhost:$Port/$instancePath/dev/packages?publisher=Microsoft&appName=System&versionText=0.0.0.0&tenant=default" -Developer
}

function Write-WebClientStartupDiagnostics([string] $Directory) {
    [xml] $configuration = Get-Content (Join-Path $Directory 'web.config') -Raw
    $hosting = $configuration.SelectSingleNode('//system.webServer/aspNetCore')
    Write-Output ("ANCM process=" + $hosting.GetAttribute('processPath') + "; hostingModel=" +
        $hosting.GetAttribute('hostingModel') + "; stdout=" + $hosting.GetAttribute('stdoutLogEnabled'))
    $logs = @(Get-ChildItem (Join-Path $Directory 'logs\stdout*.log') -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 2)
    if ($logs.Count -eq 0) { Write-Output 'ANCM stdout: no log files' }
    foreach ($log in $logs) {
        $head = (Get-Content $log.FullName -TotalCount 12 -ErrorAction Stop) -join "`n"
        $tail = (Get-Content $log.FullName -Tail 30 -ErrorAction Stop) -join "`n"
        $offset = [Math]::Max(0, $tail.Length - 600)
        Write-Output ("ANCM stdout " + $log.Name + " head: " + $head.Substring(0, [Math]::Min(600, $head.Length)) +
            "`ntail: " + $tail.Substring($offset))
    }
}

function Write-WebFailureDiagnostics {
    try {
        Import-Module WebAdministration
        $pool = Get-Item IIS:\AppPools\bcdevenv
        Write-Output ("IIS site=" + (Get-WebSiteState bcdevenv).Value + "; pool=" +
            (Get-WebAppPoolState bcdevenv).Value + "; identity=" + $pool.processModel.identityType +
            "; loadUserProfile=" + $pool.processModel.loadUserProfile)
    } catch { Write-Output ("IIS state diagnostics unavailable: " + $_.Exception.Message) }
    try {
        $module = Get-WebGlobalModule -Name AspNetCoreModuleV2
        if ($module) {
            $moduleFile = [Environment]::ExpandEnvironmentVariables($module.Image)
            $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($moduleFile).FileVersion
            Write-Output ("ANCM " + $version + "; image=" + $moduleFile)
        } else { Write-Output 'ANCM AspNetCoreModuleV2 is not registered' }
    } catch { Write-Output ("ANCM module diagnostics unavailable: " + $_.Exception.Message) }
    try {
        $application = Get-WebApplication -Site bcdevenv -Name BC
        $directory = [Environment]::ExpandEnvironmentVariables($application.PhysicalPath)
        Write-WebClientStartupDiagnostics $directory
    } catch { Write-Output ("ANCM stdout diagnostics unavailable: " + $_.Exception.Message) }
    try {
        $site = Get-Website -Name bcdevenv
        $logDirectory = Join-Path ([Environment]::ExpandEnvironmentVariables($site.logFile.directory)) ("W3SVC" + $site.Id)
        $log = Get-ChildItem (Join-Path $logDirectory 'u_ex*.log') -File -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($log) {
            $header = Get-Content $log.FullName -TotalCount 10 | Where-Object { $_ -like '#Fields: *' } | Select-Object -Last 1
            if ($header) {
                $fields = $header.Substring(9).Split(' ', [StringSplitOptions]::RemoveEmptyEntries)
                $pathIndex = [Array]::IndexOf($fields, 'cs-uri-stem')
                $statusIndex = [Array]::IndexOf($fields, 'sc-status')
                $substatusIndex = [Array]::IndexOf($fields, 'sc-substatus')
                $win32Index = [Array]::IndexOf($fields, 'sc-win32-status')
                if ($pathIndex -ge 0 -and $statusIndex -ge 0 -and $substatusIndex -ge 0 -and $win32Index -ge 0) {
                    Get-Content $log.FullName -Tail 80 | Where-Object { $_ -notlike '#*' } |
                        ForEach-Object { ,$_.Split(' ', [StringSplitOptions]::RemoveEmptyEntries) } |
                        Where-Object { $_.Length -eq $fields.Length -and $_[$pathIndex] -like '/BC/*' -and [int]$_[$statusIndex] -ge 400 } |
                        Select-Object -Last 3 | ForEach-Object {
                            Write-Output ("IIS request status=" + $_[$statusIndex] + "." + $_[$substatusIndex] + "; win32=" + $_[$win32Index])
                        }
                }
            }
        }
    } catch { Write-Output 'IIS request-status diagnostics unavailable' }
    try {
        & 'C:\Program Files\dotnet\dotnet.exe' --list-runtimes
        $providers = @('IIS AspNetCore Module V2', 'IIS AspNetCore Module', '.NET Runtime', 'Application Error',
            'MicrosoftDynamicsNAVClientWebClient', 'MicrosoftDynamicsNAVClientClientService')
        Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-30);
            Level = 1, 2, 3 } -MaxEvents 40 -ErrorAction SilentlyContinue |
            Where-Object { $_.ProviderName -in $providers -or $_.ProviderName -match 'NAV.*Server|BusinessCentral.*Server' } |
            Select-Object -First 3 | ForEach-Object {
                $message = ($_.Message -replace '\s+', ' ')
                Write-Output ("Web event " + $_.ProviderName + "/" + $_.Id + ": " +
                    $message.Substring(0, [Math]::Min(1000, $message.Length)))
            }
    } catch { Write-Output 'Web event/runtime diagnostics unavailable' }
}

$component = 'SQL'
try {
    if (-not $WebOnly) {
        $connection = New-Object System.Data.SqlClient.SqlConnection 'Server=localhost\SQLEXPRESS;Database=master;Integrated Security=true;Connect Timeout=5'
        try {
            $connection.Open()
            $command = $connection.CreateCommand()
            $command.CommandText = 'SELECT 1'
            if ($command.ExecuteScalar() -ne 1) { throw 'SQL query failed' }
        } finally { $connection.Dispose() }
        Write-Output 'SQL SELECT 1 succeeded (localhost\SQLEXPRESS; Integrated Security)'
        $component = 'BC service'
        if ((Get-Service 'MicrosoftDynamicsNavServer$BC').Status -ne 'Running') { throw 'BC service is not running' }
        Write-Output 'BC service Running'
        $component = 'BC management listener'
        $client = New-Object System.Net.Sockets.TcpClient
        try { $client.Connect('localhost', 7086) } finally { $client.Dispose() }
        Write-Output 'BC management listener reachable'
    }
    if (-not $ServicesOnly) {
        $component = 'web endpoint'
        Test-HttpEndpoint $component 'http://localhost/BC/'
        if (-not $WebOnly) {
            $component = 'developer endpoint'
            Test-DeveloperEndpoint
        }
    }
    exit 0
} catch {
    Write-Output "Readiness failed: $component; $($_.Exception.Message)"
    if ($component -eq 'SQL') {
        Write-Output ("SQL probe: localhost\SQLEXPRESS; Integrated Security; Windows user=" +
            [System.Security.Principal.WindowsIdentity]::GetCurrent().Name)
    }
    try {
        $settingsFile = 'C:\bc\Service\Instances\BC\CustomSettings.config'
        if (Test-Path $settingsFile) {
            [xml] $settings = Get-Content $settingsFile -Raw
            foreach ($key in 'DatabaseServer', 'DatabaseInstance', 'DatabaseName', 'DatabaseUserName',
                'ClientServicesCredentialType', 'ClientServicesPort', 'ClientServicesSSLEnabled',
                'ClientServicesCertificateThumbprint', 'ServicesCertificateThumbprint', 'ServicesCertificateValidationEnabled',
                'DeveloperServicesEnabled', 'DeveloperServicesPort', 'DeveloperServicesSSLEnabled') {
                $setting = $settings.SelectSingleNode("//add[@key='$key']")
                if ($setting) {
                    $value = $setting.GetAttribute('value')
                    if ($value -match '(?i)(password|pwd)\s*=') { $value = '<redacted>' }
                    Write-Output ("NST " + $key + "=" + $value)
                }
            }
        }
    } catch { Write-Output 'NST configuration diagnostics unavailable' }
    try {
        $thumbprintFile = 'C:\bcdevenv\certificate-thumbprint.txt'
        if (Test-Path $thumbprintFile) {
            $thumbprint = (Get-Content $thumbprintFile -Raw).Trim()
            $certificate = Get-Item ("Cert:\LocalMachine\My\" + $thumbprint)
            Write-Output ("Service certificate subject=" + $certificate.Subject + "; privateKey=" +
                $certificate.HasPrivateKey + "; trustedRoot=" + (Test-Path ("Cert:\LocalMachine\Root\" + $thumbprint)))
        }
    } catch { Write-Output 'Service certificate diagnostics unavailable' }
    if ($component -eq 'web endpoint') {
        Write-WebFailureDiagnostics
    }
    exit 1
}

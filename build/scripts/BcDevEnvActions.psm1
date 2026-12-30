Set-StrictMode -Version 2.0

$script:ApplicationAppId = 'c1335042-3002-4257-bf8a-75c898ccb1b8'
$script:DefaultAppsNotToPublish = @('Library - No Transactions', 'Prevent Metadata Updates Library')

function Invoke-BcDevEnvCli {
    param(
        [Parameter(Mandatory)] [string[]] $Arguments,
        [int[]] $AllowedExitCodes = @(0)
    )

    if (-not $env:BCDEVENV_CLI) { throw 'Run SetupBcDevEnv before invoking the CLI.' }
    $output = & dotnet $env:BCDEVENV_CLI @Arguments --output json --no-color
    $exitCode = $LASTEXITCODE
    if ($exitCode -notin $AllowedExitCodes) {
        if ($output) { Write-BcDevEnvFailureResult ($output -join "`n") }
        throw "bcdevenv $($Arguments[0]) $($Arguments[1]) failed (exit $exitCode); see the CLI error above."
    }
    if (-not $output) { throw 'bcdevenv returned no JSON result.' }
    return [pscustomobject]@{ ExitCode = $exitCode; Result = ($output -join "`n" | ConvertFrom-Json) }
}

# Commands such as app publish report per-item failures in the JSON result rather than on stderr.
function Write-BcDevEnvFailureResult {
    param([Parameter(Mandatory)] [string] $Json)

    try { $result = $Json | ConvertFrom-Json -ErrorAction Stop }
    catch { Write-Host $Json; return }
    $items = if ($result.PSObject.Properties['apps']) { @($result.apps) } else { @() }
    $failed = @($items | Where-Object { $_.PSObject.Properties['status'] -and $_.status -eq 'failed' })
    if (-not $failed.Count) { Write-Host ($result | ConvertTo-Json -Depth 10); return }
    foreach ($app in $failed) {
        Write-Host "::error::Failed to publish $($app.name) $($app.version): $($app.message)"
    }
    Write-Host "$($failed.Count) of $($items.Count) apps failed."
}

function Get-BcDevEnvContext {
    param([Parameter(Mandatory)] [string] $Project)

    if (-not $env:Settings) { throw 'ReadSettings did not supply the AL-Go Settings environment variable.' }
    $settings = $env:Settings | ConvertFrom-Json
    $root = if ($env:GITHUB_WORKSPACE) { $env:GITHUB_WORKSPACE } else { (Resolve-Path "$PSScriptRoot\..\..").Path }
    $projectPath = (Resolve-Path (Join-Path $root $Project)).Path
    $country = [string](Get-BcDevEnvSetting $settings country 'w1')
    if (-not $country -or $country -ieq 'base') { $country = 'w1' }
    $skip = [bool](Get-BcDevEnvSetting $settings doNotPublishApps $false)
    $compilation = Get-BcDevEnvSetting $settings workspaceCompilation
    if (-not [bool](Get-BcDevEnvSetting $compilation enabled $false)) {
        throw 'bcdevenv actions require workspaceCompilation.enabled; CompileApps supplies the packages.'
    }
    $testType = [string](Get-BcDevEnvSetting $settings testType '')
    if (-not $skip -and $testType -ieq 'Legacy') {
        throw 'Legacy tests require DemoTool web-client data generation, unsupported in the empty-database pipeline.'
    }
    if (-not $skip -and (Test-BcDevEnvIsRUProject $settings $Project)) {
        throw 'RU requires interleaving base-app installation and company initialization, unsupported in this pipeline.'
    }
    $company = [string](Get-BcDevEnvSetting $settings companyName 'CRONUS International Ltd.')
    if (-not $company) { $company = 'CRONUS International Ltd.' }
    return [pscustomobject]@{
        Root = $root; ProjectPath = $projectPath; Settings = $settings; Skip = $skip
        Country = $country; TestType = $testType; CompanyName = $company
        BucketNumber = [int](Get-BcDevEnvSetting $settings bucketNumber 0)
        RunTests = -not [bool](Get-BcDevEnvSetting $settings doNotRunTests $false)
        RunTestsInAllInstalledTestApps = [bool](Get-BcDevEnvSetting $settings runTestsInAllInstalledTestApps $false)
    }
}

function Get-BcDevEnvInstallSet {
    param(
        [Parameter(Mandatory)] [string] $ProjectPath,
        [AllowEmptyString()] [string] $InstallAppsJson = '',
        [AllowEmptyString()] [string] $InstallTestAppsJson = ''
    )

    $entries = @(Resolve-BcDevEnvAppEntries -Entries @(Read-BcDevEnvAppList $InstallAppsJson) -Kind App)
    $entries += @(Resolve-BcDevEnvAppEntries -Entries @(Read-BcDevEnvAppList $InstallTestAppsJson) -Kind TestApp)
    foreach ($kind in @('App', 'TestApp')) {
        $folder = Join-Path $ProjectPath ".buildartifacts\$($kind)s"
        if (Test-Path -LiteralPath $folder -PathType Container) {
            $entries += @(Get-ChildItem -LiteralPath $folder -Filter '*.app' -File | Sort-Object Name |
                ForEach-Object { [pscustomobject]@{ Path = $_.FullName; Kind = $kind; Wrapped = $false; Source = 'project' } })
        }
    }
    $excluded = @(Get-BcDevEnvAppsNotToPublish $ProjectPath)
    $apps = foreach ($entry in $entries) {
        $app = Read-BcDevEnvAppManifest $entry.Path
        $app | Add-Member Kind $entry.Kind
        $app | Add-Member Wrapped $entry.Wrapped
        if (-not (Test-BcDevEnvAppExcluded $app $excluded)) { $app }
        else { Write-Host "Not published: $($app.Name)" }
    }
    # Dependency ordering and validation belong to app publish, not the action.
    return @($apps | Sort-Object Path -Unique)
}

function Get-BcDevEnvTestArguments {
    param(
        [Parameter(Mandatory)] $Context,
        [Parameter(Mandatory)] [string] $Container,
        [AllowEmptyCollection()] [object[]] $Apps = @(),
        [string[]] $DisabledRoots = @(),
        [string[]] $UnstableLists = @()
    )

    $arguments = @('test', 'run', '--container', $Container, '--username', 'admin',
        '--company', $Context.CompanyName, '--results', (Join-Path $Context.ProjectPath '.buildartifacts\TestResults.xml'),
        '--batch-size', [string](Get-BcDevEnvSetting $Context.Settings bcdevenvAlToolBatchSize 1),
        '--timeout', "$([int](Get-BcDevEnvSetting $Context.Settings bcdevenvAppTestTimeoutMinutes 240))m")
    if ($Context.TestType) { $arguments += @('--test-type', $Context.TestType) }
    foreach ($app in $Apps) { $arguments += @('--app', $app.Path) }
    foreach ($root in $DisabledRoots) { $arguments += @('--disabled-tests', $root) }
    foreach ($list in $UnstableLists) { $arguments += @('--unstable-tests', $list) }
    return $arguments
}

function Receive-BcDevEnvUnstableTests {
    param([Parameter(Mandatory)] [string] $OutputDirectory)

    $artifactName = 'unstable-tests-main'
    $response = & gh api "repos/microsoft/BCApps/actions/artifacts?name=$artifactName&per_page=100"
    if ($LASTEXITCODE -ne 0) {
        Write-Host '::warning::Cannot read microsoft/BCApps unstable-tests-main; no upstream failures will be tolerated.'
        return
    }
    $artifact = ($response -join "`n" | ConvertFrom-Json).artifacts |
        Where-Object { -not $_.expired } | Sort-Object created_at -Descending | Select-Object -First 1
    if (-not $artifact) {
        Write-Host '::warning::No unexpired upstream unstable-tests-main artifact; no upstream failures will be tolerated.'
        return
    }
    & gh run download $artifact.workflow_run.id -R microsoft/BCApps --name $artifactName --dir $OutputDirectory
    if ($LASTEXITCODE -ne 0) {
        Write-Host '::warning::Cannot download unstable-tests-main; no upstream failures will be tolerated.'
        return
    }
    $list = @(Get-ChildItem -LiteralPath $OutputDirectory -Recurse -File -Filter 'unstable-tests.json')
    if ($list.Count -ne 1) { throw 'Upstream unstable-tests-main must contain exactly one unstable-tests.json.' }
    return $list[0].FullName
}

function Read-BcDevEnvUrlRange {
    param(
        [Parameter(Mandatory)] [string] $Uri,
        [AllowNull()] [Nullable[long]] $From,
        # The last byte offset, or the suffix length when From is null.
        [Parameter(Mandatory)] [long] $To
    )

    $client = [System.Net.Http.HttpClient]::new()
    $client.Timeout = [TimeSpan]::FromMinutes(5)
    try {
        for ($attempt = 1; ; $attempt++) {
            try {
                $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, $Uri)
                $request.Headers.Range = [System.Net.Http.Headers.RangeHeaderValue]::new($From, $To)
                $response = $client.SendAsync($request).GetAwaiter().GetResult()
                if ([int]$response.StatusCode -ne 206) { throw "HTTP $([int]$response.StatusCode) instead of a partial response" }
                return [pscustomobject]@{
                    Bytes       = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
                    TotalLength = [long]$response.Content.Headers.ContentRange.Length
                }
            }
            catch {
                if ($attempt -ge 3) { throw "Reading a byte range of '$(([uri]$Uri).GetLeftPart([UriPartial]::Path))' failed: $($_.Exception.Message)" }
                Start-Sleep -Seconds (5 * $attempt)
            }
        }
    }
    finally { $client.Dispose() }
}

function Save-BcDevEnvArtifactLicense {
    param(
        [Parameter(Mandatory)] [string] $ArtifactUrl,
        [Parameter(Mandatory)] [string] $Destination
    )

    # Reads only the zip directory and the license entry instead of the whole (1 GB+) artifact.
    $display = ([uri]$ArtifactUrl).GetLeftPart([UriPartial]::Path)
    $tail = (Read-BcDevEnvUrlRange -Uri $ArtifactUrl -From $null -To 65557).Bytes
    $end = -1
    for ($i = $tail.Length - 22; $i -ge 0; $i--) {
        if ([BitConverter]::ToUInt32($tail, $i) -eq 0x06054b50) { $end = $i; break }
    }
    if ($end -lt 0) { throw "The application artifact '$display' is not a zip archive." }
    $directorySize = [long][BitConverter]::ToUInt32($tail, $end + 12)
    $directoryOffset = [long][BitConverter]::ToUInt32($tail, $end + 16)
    if ($directoryOffset -eq [uint32]::MaxValue) { throw "The application artifact '$display' is a zip64 archive, which is not supported." }
    $directory = (Read-BcDevEnvUrlRange -Uri $ArtifactUrl -From $directoryOffset -To ($directoryOffset + $directorySize - 1)).Bytes

    $candidates = @()
    $position = 0
    while ($position + 46 -le $directory.Length -and [BitConverter]::ToUInt32($directory, $position) -eq 0x02014b50) {
        $nameLength = [BitConverter]::ToUInt16($directory, $position + 28)
        $name = [System.Text.Encoding]::UTF8.GetString($directory, $position + 46, $nameLength)
        if (($name -split '/')[-1] -in @('Cronus.bclicense', 'Cronus.flf')) {
            $candidates += [pscustomobject]@{
                Name           = $name
                Method         = [BitConverter]::ToUInt16($directory, $position + 10)
                CompressedSize = [long][BitConverter]::ToUInt32($directory, $position + 20)
                Size           = [long][BitConverter]::ToUInt32($directory, $position + 24)
                Offset         = [long][BitConverter]::ToUInt32($directory, $position + 42)
            }
        }
        $position += 46 + $nameLength + [BitConverter]::ToUInt16($directory, $position + 30) + [BitConverter]::ToUInt16($directory, $position + 32)
    }
    $entry = $candidates | Sort-Object { $_.Name -notlike '*.bclicense' } | Select-Object -First 1
    if (-not $entry) { throw "The application artifact '$display' has no CRONUS license." }
    if ($entry.Method -notin @(0, 8) -or $entry.CompressedSize -le 0) {
        throw "The license '$($entry.Name)' in '$display' uses unsupported zip storage (method $($entry.Method))."
    }

    $header = (Read-BcDevEnvUrlRange -Uri $ArtifactUrl -From $entry.Offset -To ($entry.Offset + 29)).Bytes
    if ([BitConverter]::ToUInt32($header, 0) -ne 0x04034b50) { throw "The license '$($entry.Name)' in '$display' has no local zip header." }
    $dataOffset = $entry.Offset + 30 + [BitConverter]::ToUInt16($header, 26) + [BitConverter]::ToUInt16($header, 28)
    $data = (Read-BcDevEnvUrlRange -Uri $ArtifactUrl -From $dataOffset -To ($dataOffset + $entry.CompressedSize - 1)).Bytes
    if ($entry.Method -eq 8) {
        $compressed = [System.IO.MemoryStream]::new($data)
        $inflate = [System.IO.Compression.DeflateStream]::new($compressed, [System.IO.Compression.CompressionMode]::Decompress)
        $output = [System.IO.MemoryStream]::new()
        try { $inflate.CopyTo($output); $data = $output.ToArray() }
        finally { $inflate.Dispose(); $compressed.Dispose(); $output.Dispose() }
    }
    if ($data.Length -ne $entry.Size) { throw "The license '$($entry.Name)' in '$display' is truncated." }

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    $path = Join-Path $Destination (($entry.Name -split '/')[-1])
    [System.IO.File]::WriteAllBytes($path, $data)
    Write-Host "Using the CRONUS license '$($entry.Name)' of the AL-Go application artifact '$display'."
    return $path
}

# Hosted Windows runners occasionally start a job before the Docker service is running.
function Wait-BcDevEnvDocker {
    param([int] $TimeoutSeconds = 300, [int] $PollSeconds = 5)

    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ($true) {
        & docker version --format '{{.Server.Version}}' *> $null
        if ($LASTEXITCODE -eq 0) { return }
        $service = Get-Service -Name docker -ErrorAction SilentlyContinue
        if (-not $service) { throw 'The Docker engine is not responding and no docker service is installed.' }
        if ([DateTime]::UtcNow -ge $deadline) {
            throw "The Docker engine did not respond within $TimeoutSeconds seconds (docker service: $($service.Status))."
        }
        if ($service.Status -eq 'Stopped') {
            Write-Host 'The Docker engine is not responding and the docker service is stopped; starting it.'
            try { Start-Service -Name docker -ErrorAction Stop }
            catch { Write-Host "Could not start the docker service yet: $($_.Exception.Message)" }
        }
        Start-Sleep -Seconds $PollSeconds
    }
}

# Like AL-Go's build containers, the task scheduler is off unless enableTaskScheduler is set:
# job queue and background sessions commit outside test isolation and leak data across codeunits.
function Get-BcDevEnvImageServerSettingArguments {
    param([AllowNull()] $Settings)

    $enable = [bool](Get-BcDevEnvSetting $Settings enableTaskScheduler $false)
    return @('--server-setting', "EnableTaskScheduler=$($enable.ToString().ToLowerInvariant())")
}

function Get-BcDevEnvSetting {
    param(
        [AllowNull()] $Settings,
        [Parameter(Mandatory = $true)] [string] $Name,
        $Default = $null
    )

    if ($null -eq $Settings) { return $Default }
    $value = $null
    $found = $false
    if ($Settings -is [System.Collections.IDictionary]) {
        foreach ($key in $Settings.Keys) {
            if ([string]::Equals([string]$key, $Name, [System.StringComparison]::OrdinalIgnoreCase)) {
                $value = $Settings[$key]
                $found = $true
                break
            }
        }
    }
    else {
        $property = $Settings.PSObject.Properties[$Name]
        if ($null -ne $property) {
            $value = $property.Value
            $found = $true
        }
    }
    if (-not $found -or $null -eq $value) { return $Default }
    return $value
}

function Get-BcDevEnvStringArray {
    param([AllowNull()] $Value)
    return @(@($Value) | Where-Object { $null -ne $_ -and -not [string]::IsNullOrWhiteSpace([string]$_) } | ForEach-Object { [string]$_ })
}

function Test-BcDevEnvIsRUProject {
    param(
        [AllowNull()] $Settings,
        [string] $Project = ''
    )

    $projectName = [string](Get-BcDevEnvSetting -Settings $Settings -Name 'projectName' -Default '')
    if ($projectName -match '\(RU\)') { return $true }
    foreach ($projectToTest in (Get-BcDevEnvStringArray (Get-BcDevEnvSetting -Settings $Settings -Name 'projectsToTest'))) {
        if ((($projectToTest -replace '\\', '/').TrimEnd('/')) -ieq 'build/projects/Apps RU') { return $true }
    }
    if ((($Project -replace '\\', '/').TrimEnd('/')) -ieq 'build/projects/Test Apps RU') { return $true }
    return $false
}

function Read-BcDevEnvAppList {
    param([AllowEmptyString()] [AllowNull()] [string] $Value)

    if ([string]::IsNullOrWhiteSpace($Value)) { return @() }
    $trimmed = $Value.Trim()
    $json = $null
    if ($trimmed.StartsWith('[')) {
        $json = $trimmed
    }
    else {
        if (-not (Test-Path -LiteralPath $trimmed -PathType Leaf)) { throw "App list '$trimmed' does not exist." }
        $json = Get-Content -LiteralPath $trimmed -Raw
    }
    if ([string]::IsNullOrWhiteSpace($json)) { return @() }
    return @(Get-BcDevEnvStringArray ($json | ConvertFrom-Json))
}

function Resolve-BcDevEnvAppEntries {
    param(
        [AllowEmptyCollection()] [string[]] $Entries = @(),
        [Parameter(Mandatory = $true)] [ValidateSet('App', 'TestApp')] [string] $Kind,
        [string] $Source = 'dependency'
    )

    $result = @()
    foreach ($entry in (Get-BcDevEnvStringArray $Entries)) {
        $path = $entry.Trim()
        $wrapped = $false
        if ($path.StartsWith('(') -and $path.EndsWith(')')) {
            $wrapped = $true
            $path = $path.Substring(1, $path.Length - 2).Trim()
        }
        if ($path -match '^[a-z][a-z0-9+.-]*://') {
            throw "App entry '$path' is a URL; the bcdevenv pipeline only installs local .app files (dependencies are downloaded by AL-Go's DownloadProjectDependencies)."
        }
        $files = @()
        if (Test-Path -LiteralPath $path -PathType Container) {
            $files = @(Get-ChildItem -LiteralPath $path -Recurse -File -Filter '*.app' | Sort-Object FullName)
        }
        elseif (Test-Path -LiteralPath $path -PathType Leaf) {
            $files = @(Get-Item -LiteralPath $path)
        }
        elseif ($path -match '[\*\?]') {
            $files = @(Get-ChildItem -Path $path -File -ErrorAction SilentlyContinue | Where-Object { $_.Extension -ieq '.app' } | Sort-Object FullName)
        }
        if ($files.Count -eq 0) {
            throw "App entry '$path' ($Kind) does not resolve to any .app file."
        }
        foreach ($file in $files) {
            $result += [pscustomobject]@{ Path = $file.FullName; Kind = $Kind; Wrapped = $wrapped; Source = $Source }
        }
    }
    return $result
}

function Read-BcDevEnvAppManifest {
    param([Parameter(Mandatory = $true)] [string] $Path)

    Add-Type -AssemblyName System.IO.Compression
    $bytes = [System.IO.File]::ReadAllBytes($Path)
    $offset = -1
    $limit = [Math]::Min($bytes.Length - 4, 4096)
    for ($i = 0; $i -le $limit; $i++) {
        if ($bytes[$i] -eq 0x50 -and $bytes[$i + 1] -eq 0x4B -and $bytes[$i + 2] -eq 0x03 -and $bytes[$i + 3] -eq 0x04) { $offset = $i; break }
    }
    if ($offset -lt 0) {
        throw "'$Path' is not a readable .app package (no zip payload found; runtime/encrypted packages are not supported)."
    }
    $zipBytes = New-Object byte[] ($bytes.Length - $offset)
    [System.Array]::Copy($bytes, $offset, $zipBytes, 0, $zipBytes.Length)

    $stream = New-Object System.IO.MemoryStream (, $zipBytes)
    try {
        $archive = New-Object System.IO.Compression.ZipArchive ($stream, [System.IO.Compression.ZipArchiveMode]::Read)
        try {
            $entry = $archive.Entries | Where-Object { $_.FullName -ieq 'NavxManifest.xml' } | Select-Object -First 1
            if ($null -eq $entry) { throw "'$Path' has no NavxManifest.xml." }
            $reader = New-Object System.IO.StreamReader ($entry.Open())
            try { $manifestText = $reader.ReadToEnd() } finally { $reader.Dispose() }
        }
        finally { $archive.Dispose() }
    }
    finally { $stream.Dispose() }

    $xml = New-Object System.Xml.XmlDocument
    $xml.LoadXml($manifestText)
    $app = $xml.SelectSingleNode("//*[local-name()='App']")
    if ($null -eq $app) { throw "'$Path' has no App element in its NavxManifest.xml." }

    $id = $app.GetAttribute('Id')
    $application = $app.GetAttribute('Application')
    $dependencies = @()
    foreach ($node in $xml.SelectNodes("//*[local-name()='Dependencies']/*[local-name()='Dependency']")) {
        $depId = $node.GetAttribute('Id')
        if (-not $depId) { $depId = $node.GetAttribute('AppId') }
        if (-not $depId) { continue }
        $minVersion = $node.GetAttribute('MinVersion')
        if (-not $minVersion) { $minVersion = $node.GetAttribute('Version') }
        if (-not $minVersion) { $minVersion = '0.0.0.0' }
        $dependencies += [pscustomobject]@{
            Id         = $depId.ToLowerInvariant()
            Name       = $node.GetAttribute('Name')
            Publisher  = $node.GetAttribute('Publisher')
            MinVersion = [version]$minVersion
        }
    }
    if ($application -and $id -ine $script:ApplicationAppId -and -not ($dependencies | Where-Object { $_.Id -eq $script:ApplicationAppId })) {
        $dependencies += [pscustomobject]@{ Id = $script:ApplicationAppId; Name = 'Application'; Publisher = 'Microsoft'; MinVersion = [version]$application }
    }

    return [pscustomobject]@{
        Path         = (Resolve-Path -LiteralPath $Path).Path
        Id           = $id.ToLowerInvariant()
        Name         = $app.GetAttribute('Name')
        Publisher    = $app.GetAttribute('Publisher')
        Version      = [version]$app.GetAttribute('Version')
        Application  = $application
        Dependencies = $dependencies
    }
}

function Get-BcDevEnvAppsNotToPublish {
    param([Parameter(Mandatory = $true)] [string] $ProjectPath)

    $names = @($script:DefaultAppsNotToPublish)
    $override = Join-Path $ProjectPath '.AL-Go/PublishBcContainerApp.ps1'
    if (Test-Path -LiteralPath $override -PathType Leaf) {
        $tokens = $null
        $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($override, [ref]$tokens, [ref]$errors)
        $commands = $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.CommandAst] }, $true)
        foreach ($command in $commands) {
            $elements = $command.CommandElements
            for ($i = 0; $i -lt $elements.Count; $i++) {
                $element = $elements[$i]
                if ($element -isnot [System.Management.Automation.Language.CommandParameterAst]) { continue }
                if ($element.ParameterName -ine 'AdditionalAppsNotToPublish') { continue }
                $argument = $element.Argument
                if ($null -eq $argument -and ($i + 1) -lt $elements.Count) { $argument = $elements[$i + 1] }
                if ($null -eq $argument) { continue }
                $strings = $argument.FindAll({ param($node) $node -is [System.Management.Automation.Language.StringConstantExpressionAst] }, $true)
                foreach ($string in $strings) { $names += $string.Value }
            }
        }
    }
    return @($names | Where-Object { $_ } | Select-Object -Unique)
}

function Test-BcDevEnvAppExcluded {
    param(
        [Parameter(Mandatory = $true)] $App,
        [AllowEmptyCollection()] [string[]] $ExcludedNames = @()
    )
    $baseName = [System.IO.Path]::GetFileNameWithoutExtension($App.Path)
    foreach ($name in $ExcludedNames) {
        if ($App.Name -eq $name) { return $true }
        if ($baseName -like "Microsoft_$($name)_*") { return $true }
    }
    return $false
}

function Get-BcDevEnvNativeTestAppNames {
    param(
        [string] $Country = 'w1',
        [string] $TestType = '',
        [int] $BucketNumber = 0,
        [AllowEmptyCollection()] [string[]] $InstalledAppNames = @()
    )

    if ([string]::IsNullOrWhiteSpace($Country) -or $Country -ieq 'base') { $Country = 'w1' }
    Import-Module (Join-Path $PSScriptRoot 'ParallelTestExecution.psm1') -DisableNameChecking -Global
    Import-Module (Join-Path $PSScriptRoot 'ALAppBuild.psm1') -DisableNameChecking -Global

    $expected = @(
        Get-ApplicationGroup -GroupName 'All' -CountryCode $Country -SkipLanguagePacks |
            Where-Object { $_.IsTest } |
            ForEach-Object { Get-AppNameFromMetadata -BuildMetadata $_ }
    )
    $installed = @($expected | Where-Object { $_ -in $InstalledAppNames } | Select-Object -Unique)
    if ($installed.Count -eq 0) { return @() }
    return @(Get-AppNamesForBucket -InstalledTestAppNames $installed -TestType $TestType -BucketNumber $BucketNumber)
}

function Get-BcDevEnvTestAppSelection {
    param(
        [AllowEmptyCollection()] [object[]] $InstalledApps = @(),
        [Parameter(Mandatory = $true)] [string] $ProjectPath,
        [Parameter(Mandatory = $true)] $Plan
    )

    $override = Join-Path $ProjectPath '.AL-Go/RunTestsInBcContainer.ps1'
    $useNativeDispatch = (Test-Path -LiteralPath $override -PathType Leaf) -and ((Get-Content -LiteralPath $override -Raw) -match 'Invoke-PerProjectTestRun')
    if ($useNativeDispatch) {
        $installedNames = @($InstalledApps | ForEach-Object { $_.Name })
        $names = @(Get-BcDevEnvNativeTestAppNames -Country $Plan.Country -TestType $Plan.TestType -BucketNumber $Plan.BucketNumber -InstalledAppNames $installedNames)
        $selected = @()
        foreach ($name in $names) {
            $selected += @($InstalledApps | Where-Object { $_.Name -eq $name } | Select-Object -First 1)
        }
        return @($selected | Where-Object { $null -ne $_ })
    }

    return @($InstalledApps | Where-Object { $_.Kind -eq 'TestApp' -and ((-not $_.Wrapped) -or $Plan.RunTestsInAllInstalledTestApps) })
}

function Get-BcDevEnvDisabledTestsRoots {
    param([Parameter(Mandatory = $true)] [string] $BaseFolder)

    $base = (Resolve-Path -LiteralPath $BaseFolder).Path.TrimEnd('\', '/')
    $skip = @('.git', 'bcdevenv', '.bcdevenv-ref') | ForEach-Object { [System.IO.Path]::Combine($base, $_) }
    $roots = New-Object System.Collections.Generic.List[string]
    $stack = New-Object System.Collections.Generic.Stack[System.IO.DirectoryInfo]
    $stack.Push([System.IO.DirectoryInfo]::new($base))
    while ($stack.Count -gt 0) {
        $directory = $stack.Pop()
        foreach ($child in $directory.EnumerateDirectories()) {
            if (($child.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
            if ($skip -contains $child.FullName) { continue }
            if ($child.Name -ieq 'DisabledTests') { $roots.Add($child.FullName); continue }
            $stack.Push($child)
        }
    }
    return @($roots | Sort-Object)
}

function Find-BcDevEnvAlToolFolder {
    param([Parameter(Mandatory = $true)] [string] $PackageDir)

    $preferred = Join-Path $PackageDir 'tools\net10.0\any'
    if (Test-Path -LiteralPath (Join-Path $preferred 'altool.dll') -PathType Leaf) { return (Resolve-Path -LiteralPath $preferred).Path }
    $toolsDir = Join-Path $PackageDir 'tools'
    $candidates = @()
    if (Test-Path -LiteralPath $toolsDir -PathType Container) {
        foreach ($framework in @(Get-ChildItem -LiteralPath $toolsDir -Directory)) {
            $folder = Join-Path $framework.FullName 'any'
            if (-not (Test-Path -LiteralPath (Join-Path $folder 'altool.dll') -PathType Leaf)) { continue }
            $version = [version]'0.0'
            if ($framework.Name -match '^net(\d+)\.(\d+)$') { $version = [version]"$($matches[1]).$($matches[2])" }
            $candidates += [pscustomobject]@{ Folder = $folder; Version = $version }
        }
    }
    if ($candidates.Count -eq 0) { throw "altool.dll (tools\<framework>\any) was not found in the AL tool package '$PackageDir'." }
    return @($candidates | Sort-Object -Property Version -Descending)[0].Folder
}

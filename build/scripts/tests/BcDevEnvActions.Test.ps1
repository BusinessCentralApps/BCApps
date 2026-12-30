Describe 'bcdevenv local actions' {
    BeforeAll {
        Import-Module "$PSScriptRoot\..\BcDevEnvActions.psm1" -Force -DisableNameChecking
        $script:originalSettings = $env:Settings
        $script:originalWorkspace = $env:GITHUB_WORKSPACE
        $script:repoRoot = (Resolve-Path "$PSScriptRoot\..\..\..").Path
        $env:GITHUB_WORKSPACE = $script:repoRoot
        function New-TestAppPackage {
            param([string] $Path, [string] $Name)
            $stream = [IO.MemoryStream]::new()
            $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
            $writer = [IO.StreamWriter]::new($zip.CreateEntry('NavxManifest.xml').Open())
            $writer.Write("<Package><App Id='$([guid]::NewGuid())' Name='$Name' Publisher='Microsoft' Version='1.0.0.0'/></Package>")
            $writer.Dispose()
            $zip.Dispose()
            [IO.File]::WriteAllBytes($Path, ([byte[]](0, 1, 2, 3) + $stream.ToArray()))
            $stream.Dispose()
        }
    }
    AfterAll {
        $env:Settings = $script:originalSettings
        $env:GITHUB_WORKSPACE = $script:originalWorkspace
    }
    It 'honors compile-only and disabled-test settings and normalizes the base country' {
        $env:Settings = '{"workspaceCompilation":{"enabled":true},"country":"base","doNotPublishApps":true,"doNotRunTests":true}'
        $context = Get-BcDevEnvContext '.'
        $context.Skip | Should -BeTrue
        $context.RunTests | Should -BeFalse
        $context.Country | Should -Be 'w1'
    }
    It 'disables the task scheduler in the image unless enableTaskScheduler is set' {
        Get-BcDevEnvImageServerSettingArguments ([pscustomobject]@{}) | Should -Be @('--server-setting', 'EnableTaskScheduler=false')
        Get-BcDevEnvImageServerSettingArguments ([pscustomobject]@{ enableTaskScheduler = $true }) | Should -Be @('--server-setting', 'EnableTaskScheduler=true')
    }
    It 'rejects unsupported Legacy and RU execution rather than reporting success' {
        $env:Settings = '{"workspaceCompilation":{"enabled":true},"testType":"Legacy"}'
        { Get-BcDevEnvContext '.' } | Should -Throw '*Legacy*'
        $env:Settings = '{"workspaceCompilation":{"enabled":true},"projectName":"Tests (RU)"}'
        { Get-BcDevEnvContext '.' } | Should -Throw '*RU*'
    }
    It 'fails when an AL-Go dependency list file is missing' {
        { Read-BcDevEnvAppList "$TestDrive\missing.json" } | Should -Throw '*does not exist*'
    }
    It 'preserves wrapped dependency test apps without selecting them by default' {
        $path = Join-Path $TestDrive 'dependency.app'
        New-TestAppPackage $path 'Dependency Tests'
        $entries = @(Resolve-BcDevEnvAppEntries -Entries @("($path)") -Kind TestApp)
        $entries.Count | Should -Be 1
        $entries[0].Wrapped | Should -BeTrue
        $app = [pscustomobject]@{ Kind = 'TestApp'; Wrapped = $true; Path = $path; Name = 'Dependency Tests' }
        $plan = [pscustomobject]@{ RunTestsInAllInstalledTestApps = $false }
        @(Get-BcDevEnvTestAppSelection -InstalledApps @($app) -ProjectPath $TestDrive -Plan $plan).Count | Should -Be 0
        $plan.RunTestsInAllInstalledTestApps = $true
        @(Get-BcDevEnvTestAppSelection -InstalledApps @($app) -ProjectPath $TestDrive -Plan $plan).Count | Should -Be 1
    }
    It 'excludes native apps not to publish and parses NAVX headers' {
        $project = Join-Path $TestDrive 'project'
        $folder = Join-Path $project '.buildartifacts\TestApps'
        New-Item $folder -ItemType Directory -Force | Out-Null
        New-TestAppPackage (Join-Path $folder 'excluded.app') 'Library - No Transactions'
        New-TestAppPackage (Join-Path $folder 'included.app') 'Example Tests'
        $apps = @(Get-BcDevEnvInstallSet $project)
        $apps.Count | Should -Be 1
        $apps[0].Name | Should -Be 'Example Tests'
        $apps[0].Kind | Should -Be 'TestApp'
    }
    It 'selects typed test apps through native country metadata and Legacy buckets' {
        $selected = @(Get-BcDevEnvNativeTestAppNames -Country w1 -TestType UnitTest -InstalledAppNames @('System Application Test', 'Tests-Local', 'Not a BCApps test'))
        $selected | Should -Contain 'System Application Test'
        $selected | Should -Not -Contain 'Tests-Local'
        $selected | Should -Not -Contain 'Not a BCApps test'
    }
    It 'discovers disabled tests outside the CLI source copy' {
        New-Item "$TestDrive\src\DisabledTests" -ItemType Directory -Force | Out-Null
        New-Item "$TestDrive\bcdevenv\DisabledTests" -ItemType Directory -Force | Out-Null
        $roots = @(Get-BcDevEnvDisabledTestsRoots $TestDrive)
        $roots.Count | Should -Be 1
        $roots[0] | Should -Be "$TestDrive\src\DisabledTests"
    }
    It 'passes all selected apps, disabled roots and unstable lists to a single CLI run' {
        $context = [pscustomobject]@{
            ProjectPath = $TestDrive; CompanyName = 'Empty Company'; TestType = 'UnitTest'
            Settings = [pscustomobject]@{ bcdevenvAlToolBatchSize = 1 }
        }
        $arguments = @(Get-BcDevEnvTestArguments -Context $context -Container 'bcdev-tests' -Apps @(
            [pscustomobject]@{ Path = 'C:\apps\one.app' }, [pscustomobject]@{ Path = 'C:\apps\two.app' }
        ) -DisabledRoots @('C:\src\DisabledTests') -UnstableLists @('C:\upstream.json', 'C:\local.json'))
        @($arguments | Where-Object { $_ -eq '--app' }).Count | Should -Be 2
        @($arguments | Where-Object { $_ -eq '--unstable-tests' }).Count | Should -Be 2
        $arguments | Should -Contain '--disabled-tests'
        $arguments | Should -Contain 'Empty Company'
        $arguments | Should -Contain (Join-Path $TestDrive '.buildartifacts\TestResults.xml')
        $arguments | Should -Not -Contain '--allow-failures'
        $arguments | Should -Not -Contain '--password'
    }
    It 'reads only the CRONUS license entry from the AL-Go application artifact' {
        $stream = [IO.MemoryStream]::new()
        $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
        $writer = [IO.StreamWriter]::new($zip.CreateEntry('database/Cronus.bak').Open())
        $writer.Write('database')
        $writer.Dispose()
        $script:license = [Text.Encoding]::Unicode.GetBytes(('CRONUS license ' * 200))
        $entry = $zip.CreateEntry('Cronus.bclicense', [IO.Compression.CompressionLevel]::Optimal).Open()
        $entry.Write($script:license, 0, $script:license.Length)
        $entry.Dispose()
        $zip.Dispose()
        $script:artifact = $stream.ToArray()
        Mock Read-BcDevEnvUrlRange -ModuleName BcDevEnvActions {
            $first = if ($null -eq $From) { $script:artifact.Length - [Math]::Min($To, $script:artifact.Length) } else { $From }
            $last = if ($null -eq $From) { $script:artifact.Length - 1 } else { $To }
            [pscustomobject]@{ Bytes = [byte[]]$script:artifact[$first..$last]; TotalLength = $script:artifact.Length }
        }

        $path = Save-BcDevEnvArtifactLicense -ArtifactUrl 'https://artifacts.example/sandbox/30.0.1.0/w1' -Destination "$TestDrive\license"

        Split-Path $path -Leaf | Should -Be 'Cronus.bclicense'
        [Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) | Should -Be ([Convert]::ToBase64String($script:license))
    }
    It 'fails clearly when the application artifact has no CRONUS license' {
        $stream = [IO.MemoryStream]::new()
        $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
        $zip.CreateEntry('manifest.json').Open().Dispose()
        $zip.Dispose()
        $script:artifact = $stream.ToArray()
        Mock Read-BcDevEnvUrlRange -ModuleName BcDevEnvActions {
            $first = if ($null -eq $From) { 0 } else { $From }
            $last = if ($null -eq $From) { $script:artifact.Length - 1 } else { $To }
            [pscustomobject]@{ Bytes = [byte[]]$script:artifact[$first..$last]; TotalLength = $script:artifact.Length }
        }

        { Save-BcDevEnvArtifactLicense -ArtifactUrl 'https://artifacts.example/sandbox/30.0.1.0/w1' -Destination "$TestDrive\none" } |
            Should -Throw '*has no CRONUS license*'
    }
    It 'starts a stopped docker service and waits until the engine responds' {
        $stubbed = -not (Get-Command docker -ErrorAction SilentlyContinue)
        if ($stubbed) { function global:docker { } }
        try {
            $script:dockerCalls = 0
            Mock docker -ModuleName BcDevEnvActions { $script:dockerCalls++; $global:LASTEXITCODE = if ($script:dockerCalls -lt 3) { 1 } else { 0 } }
            Mock Get-Service -ModuleName BcDevEnvActions { [pscustomobject]@{ Status = 'Stopped' } }
            Mock Start-Service -ModuleName BcDevEnvActions { }
            Mock Start-Sleep -ModuleName BcDevEnvActions { }

            Wait-BcDevEnvDocker -TimeoutSeconds 60

            $script:dockerCalls | Should -Be 3
            Should -Invoke Start-Service -ModuleName BcDevEnvActions -Times 2 -Exactly
        }
        finally {
            if ($stubbed) { Remove-Item Function:\docker }
        }
    }
    Context 'CLI result handling' {
        BeforeEach {
            $script:previousCli = $env:BCDEVENV_CLI
            $env:BCDEVENV_CLI = 'C:\cli\bcdevenv.dll'
        }
        AfterEach { $env:BCDEVENV_CLI = $script:previousCli }
        It 'retains exit 3 and the failure report without treating infrastructure errors as tests' {
            Mock dotnet -ModuleName BcDevEnvActions {
                $global:LASTEXITCODE = 3
                '{"failed":1,"tolerated":0}'
            }
            $result = Invoke-BcDevEnvCli -Arguments @('test', 'run') -AllowedExitCodes @(0, 3)
            $result.ExitCode | Should -Be 3
            $result.Result.failed | Should -Be 1
            Mock dotnet -ModuleName BcDevEnvActions { $global:LASTEXITCODE = 1; '{"failed":0}' }
            { Invoke-BcDevEnvCli -Arguments @('test', 'run') -AllowedExitCodes @(0, 3) } | Should -Throw '*exit 1*'
        }
        It 'rejects a success exit without a structured result' {
            Mock dotnet -ModuleName BcDevEnvActions { $global:LASTEXITCODE = 0 }
            { Invoke-BcDevEnvCli -Arguments @('app', 'publish') } | Should -Throw '*no JSON*'
        }
        It 'reports the failed apps of a partially failed publish before failing' {
            Mock dotnet -ModuleName BcDevEnvActions {
                $global:LASTEXITCODE = 1
                '{"apps":[{"name":"A","version":"1.0.0.0","status":"installed","message":""},{"name":"B","version":"2.0.0.0","status":"failed","message":"Sync failed"}]}'
            }
            Mock Write-Host -ModuleName BcDevEnvActions { }
            { Invoke-BcDevEnvCli -Arguments @('app', 'publish') } | Should -Throw '*exit 1*'
            Should -Invoke Write-Host -ModuleName BcDevEnvActions -Times 1 -Exactly -ParameterFilter { $Object -eq '::error::Failed to publish B 2.0.0.0: Sync failed' }
        }
    }
}

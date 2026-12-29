$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$features = Install-WindowsFeature Web-Server, Web-WebSockets, Web-Windows-Auth
if (-not $features.Success) { throw 'IIS feature installation failed.' }
foreach ($channel in '8.0', '10.0') {
    $metadata = Invoke-RestMethod "https://builds.dotnet.microsoft.com/dotnet/release-metadata/$channel/releases.json"
    $file = $metadata.releases[0].'aspnetcore-runtime'.files | Where-Object name -eq 'dotnet-hosting-win.exe' | Select-Object -First 1
    if (-not $file) { throw "No IIS hosting bundle in the .NET $channel release metadata." }
    $installer = "C:\bcdevenv-setup\hosting-$channel.exe"
    Invoke-WebRequest -UseBasicParsing $file.url -OutFile $installer
    if ((Get-FileHash $installer -Algorithm SHA512).Hash -ne $file.hash) { throw 'IIS hosting bundle hash mismatch.' }
    $process = Start-Process $installer -ArgumentList '/install', '/quiet', '/norestart' -Wait -PassThru
    if ($process.ExitCode -notin 0, 3010) { throw "IIS hosting bundle installation failed: $($process.ExitCode)" }
    Remove-Item $installer -Force
}

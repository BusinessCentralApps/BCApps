$ErrorActionPreference = 'Stop'
$certificate = New-SelfSignedCertificate -DnsName BC, localhost -CertStoreLocation Cert:\LocalMachine\My `
    -KeyAlgorithm RSA -KeyLength 2048 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears(5)
$rsa = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($certificate)
try {
    $keyFile = Join-Path $env:ProgramData ('Microsoft\Crypto\Keys\' + $rsa.Key.UniqueName)
    $acl = Get-Acl $keyFile
    $rule = New-Object System.Security.AccessControl.FileSystemAccessRule('NT AUTHORITY\NETWORK SERVICE', 'Read', 'Allow')
    $acl.AddAccessRule($rule)
    Set-Acl $keyFile $acl
} finally { $rsa.Dispose() }
$certificate.Thumbprint | Set-Content C:\bcdevenv\certificate-thumbprint.txt

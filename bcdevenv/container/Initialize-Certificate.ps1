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
$publicCertificate = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($certificate.RawData)
try {
    foreach ($name in 'Root', 'TrustedPeople') {
        $store = [System.Security.Cryptography.X509Certificates.X509Store]::new($name, 'LocalMachine')
        try {
            $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
            $store.Add($publicCertificate)
        } finally { $store.Dispose() }
    }
} finally { $publicCertificate.Dispose() }
$certificate.Thumbprint | Set-Content C:\bcdevenv\certificate-thumbprint.txt

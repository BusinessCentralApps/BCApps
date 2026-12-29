param([switch] $ServicesOnly)
$ErrorActionPreference = 'Stop'
try {
    $connection = New-Object System.Data.SqlClient.SqlConnection 'Server=localhost\SQLEXPRESS;Database=master;Integrated Security=true;Connect Timeout=5'
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = 'SELECT 1'
        if ($command.ExecuteScalar() -ne 1) { throw 'SQL query failed' }
    } finally { $connection.Dispose() }
    if ((Get-Service 'MicrosoftDynamicsNavServer$BC').Status -ne 'Running') { throw 'BC service is not running' }
    $client = New-Object System.Net.Sockets.TcpClient
    try { $client.Connect('localhost', 7086) } finally { $client.Dispose() }
    if (-not $ServicesOnly) {
        foreach ($url in 'http://localhost/BC/', 'http://localhost:7049/BC/dev') {
            $request = [System.Net.HttpWebRequest]::Create($url)
            $request.Timeout = 5000
            try { $response = $request.GetResponse() }
            catch [System.Net.WebException] {
                $response = $_.Exception.Response
                if (-not $response) { throw }
            }
            try {
                $status = [int] $response.StatusCode
                if ($status -notin 200, 204, 301, 302, 303, 307, 308, 401, 403, 405) {
                    throw "Endpoint $url returned HTTP $status"
                }
            } finally { $response.Close() }
        }
    }
    exit 0
} catch {
    Write-Error $_
    exit 1
}

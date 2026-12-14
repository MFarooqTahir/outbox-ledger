#Requires -Version 7.2
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$base = 'http://127.0.0.1:5158'
$key = [guid]::NewGuid().ToString()
docker compose up -d --wait postgres
if ($LASTEXITCODE) { throw 'PostgreSQL did not start' }
dotnet restore --locked-mode
if ($LASTEXITCODE) { throw 'Restore failed' }
dotnet build Api -c Release --no-restore
if ($LASTEXITCODE) { throw 'Build failed' }
$options = @{ FilePath = 'dotnet'; ArgumentList = @('Api/bin/Release/net11.0/Api.dll','--urls',$base); PassThru = $true }
if ($IsWindows) { $options.WindowStyle = 'Hidden' }
$api = Start-Process @options
$client = [Net.Http.HttpClient]::new()
$client.Timeout = [timespan]::FromSeconds(15)
try {
    $deadline = [datetime]::UtcNow.AddSeconds(45)
    do {
        if ($api.HasExited -or [datetime]::UtcNow -gt $deadline) { throw 'API startup failed' }
        try {
            if ($client.GetAsync("$base/payments/$key").Result.StatusCode -eq 404) { break }
        } catch { }
        Start-Sleep -Milliseconds 200
    } while ($true)
    $client.DefaultRequestHeaders.Add('Idempotency-Key', $key)
    $requests = foreach ($i in 1..10) {
        $body = [Net.Http.StringContent]::new('{"amountMinor":1250,"currency":"USD","accountId":"demo-buyer"}',[Text.Encoding]::UTF8,'application/json')
        $client.PostAsync("$base/payments",$body)
    }
    $ids = foreach ($task in $requests) {
        $response = $task.GetAwaiter().GetResult()
        if ($response.StatusCode -ne 202) { throw $response.StatusCode }
        ($response.Content.ReadAsStringAsync().Result | ConvertFrom-Json).id
    }
    $id = [guid]$ids[0]
    if ($ids.Count -ne 10 -or ($ids | Sort-Object -Unique).Count -ne 1) { throw 'Expected one ID' }
    $state = (Invoke-RestMethod "$base/payments/$id").state
    $query = @"
SELECT count(DISTINCT p."Id"), count(e."Id")
FROM "Payments" p LEFT JOIN "Events" e ON e."PaymentId"=p."Id"
WHERE p."Key"='$key' AND p."Id"='$id';
"@
    $counts = $query | docker compose exec -T postgres psql -U demo -d ledger -At
    if ($counts -ne '1|1' -or $state -ne 'Requested') { throw 'Unexpected database state' }
    "10 accepted | 1 payment | 1 event | $state | $id"
} finally {
    $client.Dispose()
    if (!$api.HasExited) { $api.Kill(); $api.WaitForExit() }
}

#Requires -Version 7.2
param([switch]$Record)
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot)
$project = 'recovery' + [guid]::NewGuid().ToString('N')
$compose = @('compose','-p',$project,'-f','compose.yaml','-f','compose.worker.yaml')
$worker = 'Worker/bin/Release/net11.0/Worker.dll'
$base = 'http://127.0.0.1:5159'
$env:LEDGER_PORT = '55433'
$env:BROKER_PORT = '5673'
$env:ConnectionStrings__Ledger = 'Host=127.0.0.1;Port=55433;Username=demo;Password=local-demo;Database=ledger'
$env:Broker = 'amqp://guest:guest@127.0.0.1:5673/'
$env:Simulator = 'success'
$env:Logging__LogLevel__Default = 'Warning'

function Show-Step([string]$message) {
    Write-Host $message
    if ($Record) {
        $line = @($timer.Elapsed.TotalSeconds,'o',"$message`r`n")
        ConvertTo-Json -InputObject $line -Compress | Add-Content docs/recovery.cast
    }
}
function Invoke-Barrier([string]$stage) {
    $info = [Diagnostics.ProcessStartInfo]::new('dotnet',$worker)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.Environment['TestBarrier'] = $stage
    $child = [Diagnostics.Process]::Start($info)
    try {
        $result = $child.StandardOutput.ReadLineAsync().WaitAsync([timespan]::FromSeconds(45)).GetAwaiter().GetResult()
        if ($result -ne $stage) { throw "Expected $stage, got $result" }
    } finally {
        if (!$child.HasExited) { $child.Kill() }
        $child.WaitForExit()
        $child.Dispose()
    }
}
function Read-Report {
    $json = dotnet $worker reconcile
    if ($LASTEXITCODE) { throw 'Reconciliation failed' }
    $report = $json | ConvertFrom-Json
    if ($report.Payments.Count -ne 1) { throw 'Expected one payment' }
    return $report.Payments[0]
}
dotnet restore --locked-mode
if ($LASTEXITCODE) { throw 'Restore failed' }
dotnet build -c Release --no-restore
if ($LASTEXITCODE) { throw 'Build failed' }
try {
    docker @compose up -d --wait --wait-timeout 120
    if ($LASTEXITCODE) { throw 'Services unavailable' }
    $options = @{ FilePath='dotnet'; ArgumentList=@('Api/bin/Release/net11.0/Api.dll','--urls',$base); PassThru=$true }
    if ($IsWindows) { $options.WindowStyle = 'Hidden' }
    $api = Start-Process @options
    $deadline = [datetime]::UtcNow.AddSeconds(45)
    do {
        if ($api.HasExited -or [datetime]::UtcNow -gt $deadline) { throw 'API unavailable' }
        try {
            $probe = Invoke-WebRequest "$base/payments/$([guid]::NewGuid())" -SkipHttpErrorCheck -TimeoutSec 2
            if ($probe.StatusCode -eq 404) { break }
        } catch {}
        Start-Sleep -Milliseconds 200
    } while ($true)
    if ($Record) {
        '{"version":2,"width":100,"height":18,"title":"Outbox Ledger recovery"}' | Set-Content docs/recovery.cast
        $timer = [Diagnostics.Stopwatch]::StartNew()
    }
    $ids = foreach ($i in 1..2) {
        (Invoke-RestMethod "$base/payments" -Method Post -ContentType application/json -Headers @{'Idempotency-Key'='sample'} -Body '{"amountMinor":1250,"currency":"USD","accountId":"demo-buyer"}').id
    }
    $id = [guid]$ids[0]
    if ($ids[0] -ne $ids[1]) { throw 'Duplicate payment' }
    Show-Step "POST /payments twice | 1250 USD cents | $id"
    Invoke-Barrier gateway
    $row = Read-Report
    if ($row.Results.Count -ne 1 -or !$row.Results[0].Success -or $row.Entries.Count -or $row.Verdict -ne 'Pending') { throw 'Wrong crash window' }
    Show-Step 'Stopped worker after gateway commit | 1 success | 0 entries | Pending'
    Invoke-Barrier drained
    $eventId = 'SELECT "Id" FROM "Events";' | docker @compose exec -T postgres psql -U demo -d ledger -At
    $reply = dotnet $worker replay --event-id $eventId
    if ($LASTEXITCODE -or $reply -ne 'No change') { throw 'Unexpected replay' }
    $row = Read-Report
    if ($row.State -ne 'Posted' -or $row.Entries.Count -ne 2 -or $row.Results.Count -ne 1 -or $row.Net.'demo-buyer' -ne -1250) { throw 'Incorrect charge' }
    Show-Step "Restart and replay | $reply | Posted | 1 charge | debit 1250 | credit 1250"
    $refs = foreach ($i in 1..2) { (Invoke-RestMethod "$base/payments/$id/reversals" -Method Post).operationId }
    if (!$refs[0] -or $refs[0] -ne $refs[1]) { throw 'Duplicate reversal' }
    Show-Step "POST reversal twice | $($refs[0])"
    Invoke-Barrier drained
    $row = Read-Report
    if ($row.State -ne 'Reversed' -or $row.Entries.Count -ne 4 -or $row.Results.Count -ne 2 -or $row.Net.'demo-buyer' -ne 0 -or $row.Net.settlement -ne 0) { throw 'Incorrect reversal' }
    Show-Step 'Reversed | 1 reversal | 4 entries | demo-buyer 0 | settlement 0 | clean report'
    if ($Record) { dotnet $worker reconcile | ConvertFrom-Json | ConvertTo-Json -Depth 10 | Set-Content docs/reconciliation-sample.json }
    $bad = dotnet $worker reconcile --fixture duplicate
    if ($LASTEXITCODE -ne 1 -or ($bad | ConvertFrom-Json).Errors -ne 1) { throw 'Fixture was not detected' }
    Show-Step 'Extra balanced pair in memory | mismatch | exit 1'
    $null = Read-Report
    Show-Step 'Database unchanged | exit 0'
} finally {
    if ($api -and !$api.HasExited) { $api.Kill(); $api.WaitForExit() }
    docker @compose down -v
}

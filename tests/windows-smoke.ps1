# Windows smoke test for the published SboxServerConsole.exe.
#
# The unit tests run on Linux, so the Windows-only paths (ConPTY, the job object,
# HTTP.sys and the service manager) are exercised here instead, against cmd.exe
# as a stand-in server: it reads commands from its console and answers them, which
# is the whole contract the agent relies on. Run as Administrator (CI runners are).
param(
    [Parameter(Mandatory = $true)] [string] $Exe
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$Exe = (Resolve-Path $Exe).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ("ssc-smoke-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $work | Out-Null
$port = 27019
$base = "http://127.0.0.1:$port"
$headers = @{ 'X-RCON-Password' = 'ci-password' }
$failures = 0

function Check($ok, $what) {
    if ($ok) { Write-Host "PASS  $what" } else { Write-Host "FAIL  $what"; $script:failures++; Show-History }
}
# On a failure, show what the agent and the child printed, so a CI run says why.
function Show-History {
    if ($script:historyShown) { return }
    $script:historyShown = $true
    try {
        $h = Invoke-RestMethod "$base/history?count=40" -Headers $headers -TimeoutSec 5
        foreach ($e in $h.entries) { Write-Host ("      [{0}] {1}" -f $e.stream, $e.line) }
    } catch { Write-Host "      (history unavailable: $($_.Exception.Message))" }
}
function Get-Health { try { Invoke-RestMethod "$base/health" -TimeoutSec 5 } catch { $null } }
function Post($path, $body = '{}') {
    Invoke-RestMethod "$base$path" -Method Post -Headers $headers -Body $body -ContentType 'application/json' -TimeoutSec 60
}
# GET /health written by hand, so the Host header can claim anything. Returns the status, or 0 when
# no answer came back.
function Get-RawStatus([string] $address, [string] $claimed) {
    $client = [Net.Sockets.TcpClient]::new()
    try {
        $client.ReceiveTimeout = 5000
        $client.Connect($address, $port)
        $net = $client.GetStream()
        $request = [Text.Encoding]::ASCII.GetBytes("GET /health HTTP/1.1`r`nHost: ${claimed}`r`nConnection: close`r`n`r`n")
        $net.Write($request, 0, $request.Length)
        $first = [IO.StreamReader]::new($net, [Text.Encoding]::ASCII).ReadLine()
        if ($first -match '^HTTP/1\.[01] ([0-9]{3})') { return [int]$Matches[1] }
    } catch { } finally { $client.Dispose() }
    return 0
}
function Wait-Until([scriptblock] $cond, [int] $seconds = 30) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) { if (& $cond) { return $true }; Start-Sleep -Milliseconds 500 }
    return [bool](& $cond)
}
function Cmd-Children { @(Get-CimInstance Win32_Process -Filter "Name = 'cmd.exe'" | Where-Object { $_.CommandLine -like '*ssc-smoke-child*' }) }

# The child's arguments carry PowerShell that would create these files if anything read them as script;
# they must reach the stand-in exactly as written instead.
$marker1 = Join-Path $work 'ps-ran-1.txt'
$marker2 = Join-Path $work 'ps-ran-2.txt'

$config = @{
    'exe'              = "$env:SystemRoot\System32\cmd.exe"
    'game-dir'         = $work
    'child-args'       = "/q /k title ssc-smoke-child `$(New-Item -ItemType File -Path $marker1) ; New-Item -ItemType File -Path $marker2"
    'child-port'       = 27015
    'listen-port'      = $port
    'rcon-port'        = 27020
    'bind'             = '+'
    'rcon-password'    = 'ci-password'
    'shutdown-command' = 'exit'
    'query-poll-sec'   = 0
    'audit-log'        = (Join-Path $work 'audit.jsonl')
    'banlist'          = (Join-Path $work 'bans.json')
}
$configPath = Join-Path $work 'config.json'
$config | ConvertTo-Json | Set-Content -Path $configPath -Encoding UTF8

# ---- console mode ----
$agent = Start-Process -FilePath $Exe -ArgumentList @('--config-file', "`"$configPath`"") -PassThru -WindowStyle Hidden
try {
    Check (Wait-Until { (Get-Health).child_alive -eq $true }) 'agent serves /health with the child running'
    $null = Wait-Until { (Cmd-Children).Count -gt 0 } 15
    $childLine = @(Cmd-Children | ForEach-Object { $_.CommandLine }) -join ' '
    $argsOk = $childLine -like "*ssc-smoke-child `$(New-Item -ItemType File -Path $marker1) ; New-Item*"
    if (-not $argsOk) { Write-Host "      child command line: $childLine" }
    Check $argsOk 'the child receives its arguments exactly as written'
    Check (-not (Test-Path $marker1) -and -not (Test-Path $marker2)) 'nothing in the arguments runs as PowerShell'

    # 'bind' = '+' opens RCON only. HTTP.sys owns the web port, so what counts is whether
    # the agent answers there, not whether something accepts the connection.
    $own = (Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -notlike '127.*' -and $_.AddressState -eq 'Preferred' } | Select-Object -First 1).IPAddress
    Check ([bool]$own) 'this computer has a network address of its own (without one, the checks on it cannot run)'
    if ($own) {
        $rconOpen = $false
        $tcp = [Net.Sockets.TcpClient]::new()
        try { $tcp.Connect($own, 27020); $rconOpen = $tcp.Connected } catch { } finally { $tcp.Dispose() }
        Check $rconOpen "bind opens RCON on the computer's own address ($own)"
        $webStatus = 0
        try { $webStatus = [int](Invoke-WebRequest "http://${own}:$port/health" -TimeoutSec 5 -UseBasicParsing).StatusCode } catch { }
        Check ($webStatus -ne 200) "bind does not open the dashboard and API there (status $webStatus)"

        # A caller from outside can claim to be local in the Host header. The first check proves
        # that a request written this way is answered at all where it should be.
        $rawStatus = Get-RawStatus '127.0.0.1' "127.0.0.1:$port"
        Check ($rawStatus -eq 200) "a request written by hand is answered on 127.0.0.1 (status $rawStatus)"
        foreach ($claimed in "127.0.0.1:$port", "localhost:$port") {
            $rawStatus = Get-RawStatus $own $claimed
            Check ($rawStatus -ne 200) "the own address with 'Host: $claimed' does not open them either (status $rawStatus)"
        }
    }

    $r = Post '/execute?collect=1&wait_ms=2000' '{"cmd":"echo ci-marker-4711"}'
    Check ([bool]($r.output | Where-Object { $_.stream -eq 'stdout' -and $_.line -match 'ci-marker-4711' })) 'a command reaches the child through ConPTY and its output comes back'
    Check (-not ($r.output | Where-Object { $_.stream -eq 'stdout' -and $_.line.Trim() -eq '>' })) 'no bare prompt lines in the output'

    $st = Invoke-RestMethod "$base/status" -Headers $headers
    Check ($st.server_pid -gt 0 -and $st.server_pid -ne $st.child_pid) "status reports the server process, not the wrapper (child $($st.child_pid), server $($st.server_pid))"

    $null = Post '/server/stop'
    Check (Wait-Until { (Get-Health).child_alive -eq $false }) 'stop stops the child'
    Start-Sleep -Seconds 2
    Check ((Get-Health) -ne $null -and -not $agent.HasExited) 'the agent keeps running after a stop'

    $null = Post '/server/start'
    Check (Wait-Until { (Get-Health).child_alive -eq $true }) 'start brings the child back'

    $before = (Get-Health).child_pid
    $null = Post '/server/restart'
    Check (Wait-Until { $h = Get-Health; $h.child_alive -and $h.child_pid -ne $before }) 'restart replaces the child'

    $bad = $null
    try { Post '/bans' '{"steamid":"STEAM_0:1:1"}' | Out-Null } catch { $bad = [int]$_.Exception.Response.StatusCode }
    Check ($bad -eq 400) 'a ban that could never match is refused'
}
finally {
    if (-not $agent.HasExited) { Stop-Process -Id $agent.Id -Force }
}
Check (Wait-Until { (Cmd-Children).Count -eq 0 } 15) 'killing the agent takes the child with it (job object)'

# ---- service mode ----
# Installed from a folder with a space in its name, by the Windows PowerShell 5.1 every Windows has:
# it drops quotes inside the arguments it passes to a program, which this one (PowerShell 7) does not.
$scripts = Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts'
$spaced = Join-Path $work 'with a space'
New-Item -ItemType Directory -Path $spaced | Out-Null
$serviceExe = Join-Path $spaced 'SboxServerConsole.exe'
$serviceConfig = Join-Path $spaced 'config.json'
Copy-Item -LiteralPath $Exe -Destination $serviceExe
Copy-Item -LiteralPath $configPath -Destination $serviceConfig
& "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File (Join-Path $scripts 'install-service.ps1') -ExePath $serviceExe -ConfigPath $serviceConfig -ServiceName 'SboxServerConsoleSmoke'
Check ($LASTEXITCODE -eq 0) 'install-service.ps1 runs in Windows PowerShell 5.1'
$servicePath = (Get-CimInstance Win32_Service -Filter "Name = 'SboxServerConsoleSmoke'").PathName
if ($servicePath) { Write-Host "      service command line: $servicePath" }
Check ($servicePath -match '^"[^"]+\\with a space\\SboxServerConsole\.exe" --windows-service --config-file "[^"]+\\with a space\\config\.json"$') 'the service command line keeps the quotes around paths with a space'
try {
    Start-Service -Name 'SboxServerConsoleSmoke'
    Check ((Get-Service 'SboxServerConsoleSmoke').Status -eq 'Running') 'the service starts and reports Running'
    Check (Wait-Until { (Get-Health).child_alive -eq $true }) 'the service runs the agent and the child'
    Stop-Service -Name 'SboxServerConsoleSmoke'
    Check ((Get-Service 'SboxServerConsoleSmoke').Status -eq 'Stopped') 'the service stops cleanly'
    Check (Wait-Until { (Cmd-Children).Count -eq 0 } 15) 'stopping the service stops the child'
}
finally {
    & (Join-Path $scripts 'uninstall-service.ps1') -ServiceName 'SboxServerConsoleSmoke'
}

Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
if ($failures -gt 0) { Write-Host "$failures check(s) failed"; exit 1 }
Write-Host 'windows smoke test passed'

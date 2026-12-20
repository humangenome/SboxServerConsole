# Installs SboxServerConsole as a Windows service.
# Run as Administrator. The exe path and config path you pass here are baked
# into the service binPath; reinstall to change them. Use absolute paths inside
# the config file: a service starts in C:\Windows\System32.
#
# Note on session visibility: services run under Session 0 by default and the
# child sbox-server.exe process will not appear in the interactive desktop's
# Task Manager. If you need the server visible while RDP'd in, run
# SboxServerConsole.exe directly from a startup script under your interactive
# user instead of using a service.

param(
    [Parameter(Mandatory=$true)] [string] $ExePath,
    [Parameter(Mandatory=$true)] [string] $ConfigPath,
    [string] $ServiceName = "SboxServerConsole",
    [string] $DisplayName = "SboxServerConsole",
    [string] $Description = "Runs the s&box dedicated server with Source RCON, a web console, bans and scheduled commands.",
    [ValidateSet("auto", "delayed-auto", "demand", "disabled")]
    [string] $Start = "auto",
    [string] $Username = "",
    [string] $Password = ""
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path $ExePath))    { throw "exe not found: $ExePath" }
if (-not (Test-Path $ConfigPath)) { throw "config not found: $ConfigPath" }

$ExePath    = (Resolve-Path $ExePath).Path
$ConfigPath = (Resolve-Path $ConfigPath).Path

$existing = sc.exe query $ServiceName 2>$null
if ($LASTEXITCODE -eq 0) {
    Write-Host "[install-service] service '$ServiceName' already exists; stopping and removing first."
    sc.exe stop   $ServiceName | Out-Null
    Start-Sleep -Seconds 2
    sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 1
}

# Both paths keep their quotes, so a folder with a space in its name works.
# --windows-service makes the agent talk to the service manager; without it
# Windows gives up on the service after about 30 seconds (error 1053).
$binPath = "`"$ExePath`" --windows-service --config-file `"$ConfigPath`""

# New-Service hands this line to Windows as it is. Windows PowerShell 5.1 drops the
# quotes inside an argument it passes to a program, so sc.exe create got the paths
# without them, and a path with a space did not install.
$startup = switch ($Start) { "demand" { "Manual" } "disabled" { "Disabled" } default { "Automatic" } }
New-Service -Name $ServiceName -BinaryPathName $binPath -DisplayName $DisplayName -StartupType $startup | Out-Null

# The settings New-Service does not have in Windows PowerShell 5.1.
$change = @()
if ($Start -eq "delayed-auto") { $change += @("start=", "delayed-auto") }
if ($Username) {
    $change += @("obj=", $Username)
    if ($Password) { $change += @("password=", $Password) }
}
if ($change) {
    & sc.exe config $ServiceName @change | Out-Null
    if ($LASTEXITCODE -ne 0) {
        $code = $LASTEXITCODE
        & sc.exe delete $ServiceName | Out-Null
        throw "sc.exe config failed (exit $code); the service was not installed"
    }
}

& sc.exe description $ServiceName $Description | Out-Null

# Restart on failure: 1st 5s, 2nd 5s, 3rd 60s, reset counter after 1 day.
# failureflag 1 also applies these when the agent stops itself with a non-zero
# exit code (the server kept crashing and auto-restart gave up: exit code 4).
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/restart/60000 | Out-Null
& sc.exe failureflag $ServiceName 1 | Out-Null

Write-Host "[install-service] installed: $ServiceName"
Write-Host "[install-service] binPath  : $binPath"
Write-Host "[install-service] start it : Start-Service $ServiceName"
Write-Host "[install-service] watch it : the dashboard and /history on the listen port, and the file set by audit-log"

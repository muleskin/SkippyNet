<#
.SYNOPSIS
  Install or redeploy SkippyNet as the Windows service "Skippy".

.DESCRIPTION
  1. (as you)  dotnet publish -> .\publish
  2. (elevated, one UAC prompt) stop the service, copy .\publish -> .\service, create skippy.env
     if missing, register the service (Automatic, LocalSystem, restart on failure), start it,
     and wait for /healthz.

  Settings live in .\service\skippy.env (KEY=VALUE, same variables as README.md). It is never
  overwritten, so edit it and run:  Restart-Service Skippy
  Re-run this script after code changes to redeploy.

  It also (re)starts the desktop agent, "Skippy.exe agent", as you, and puts a shortcut to it in
  your Startup folder: the service can't play sound, so the agent rings timers and plays music.

.PARAMETER Uninstall
  Stop and delete the service (leaves .\service on disk).
#>
param(
    [switch]$Uninstall,
    [switch]$Elevated,      # internal: second, elevated phase
    [int]$Port = 8080
)
$ErrorActionPreference = 'Stop'
$Name    = 'Skippy'
$Root    = $PSScriptRoot
$Publish = Join-Path $Root 'publish'
$Svc     = Join-Path $Root 'service'
$Exe     = Join-Path $Svc 'Skippy.exe'

function Test-Admin {
    ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
}

# The desktop agent ("Skippy.exe agent": tray icon, alarms, music) runs from .\service as you,
# so it is stopped before the copy and started again afterwards, outside the elevated phase.
$Startup  = [Environment]::GetFolderPath('Startup')
$AgentLnk = Join-Path $Startup 'Skippy Agent.lnk'
function Stop-Agent {
    Get-CimInstance Win32_Process -Filter "Name = 'Skippy.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.ExecutablePath -eq $Exe -and $_.CommandLine -match '\sagent\b' } |
        ForEach-Object { Write-Host "Stopping Skippy agent (pid $($_.ProcessId)) ..."; Stop-Process -Id $_.ProcessId -Force -Confirm:$false }
}
function Start-Agent {
    if (-not (Test-Path $Exe)) { return }
    $sh = New-Object -ComObject WScript.Shell
    $l = $sh.CreateShortcut($AgentLnk)
    $l.TargetPath = $Exe; $l.Arguments = 'agent'; $l.WorkingDirectory = $Svc
    $l.Description = 'Skippy agent: rings timers and plays music for the Skippy service'
    $l.WindowStyle = 7
    $l.Save()
    Start-Process -FilePath $Exe -ArgumentList 'agent' -WorkingDirectory $Svc -WindowStyle Hidden
    Write-Host "Skippy agent started (tray icon); it starts at logon from $AgentLnk"
}

if (-not $Elevated) {
    Stop-Agent
    if ($Uninstall) { Remove-Item $AgentLnk -ErrorAction SilentlyContinue }
    if (-not $Uninstall) {
        Write-Host "Publishing to $Publish ..."
        & dotnet publish (Join-Path $Root 'SkippyNet.csproj') -c Release -f net10.0-windows10.0.19041.0 -r win-x64 --self-contained false `
            -p:PublishSingleFile=true -p:DebugType=none -o $Publish -v q
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
    }
    if (-not (Test-Admin)) {
        $log = Join-Path $env:TEMP 'skippy-install.log'
        Remove-Item $log -ErrorAction SilentlyContinue
        Write-Host 'Requesting elevation (UAC) ...'
        $p = Start-Process powershell.exe -Verb RunAs -Wait -PassThru -ArgumentList (
            "-NoProfile -ExecutionPolicy Bypass -Command `"& '$PSCommandPath' -Elevated -Port $Port $(if ($Uninstall) {'-Uninstall'}) *> '$log'; exit `$LASTEXITCODE`"")
        Get-Content $log -ErrorAction SilentlyContinue
        if (-not $Uninstall -and $p.ExitCode -eq 0) { Start-Agent }
        exit $p.ExitCode
    }
}

# ---------------- elevated phase ----------------
$existing = Get-Service -Name $Name -ErrorAction SilentlyContinue

if ($Uninstall) {
    if ($existing) {
        if ($existing.Status -ne 'Stopped') { Stop-Service $Name -Force; $existing.WaitForStatus('Stopped', '00:00:30') }
        & sc.exe delete $Name | Out-Host
        Write-Host "Service '$Name' removed. Files left in $Svc"
    } else { Write-Host "Service '$Name' is not installed." }
    exit 0
}

if ($existing -and $existing.Status -ne 'Stopped') {
    Write-Host "Stopping $Name ..."
    Stop-Service $Name -Force
    $existing.WaitForStatus('Stopped', '00:00:30')
}

Write-Host "Copying $Publish -> $Svc ..."
New-Item -ItemType Directory -Force $Svc | Out-Null
& robocopy $Publish $Svc /E /NFL /NDL /NJH /NJS /NP /XF skippy.env | Out-Null
if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE)" }

$envFile = Join-Path $Svc 'skippy.env'
if (-not (Test-Path $envFile)) {
    @"
# SkippyNet service settings (KEY=VALUE). Edit, then: Restart-Service Skippy
# Full list of variables: README.md
PORT=$Port
DEMO_BIND=127.0.0.1
OLLAMA_URL=http://localhost:11434
DEMO_MODEL=qwen2.5-coder:7b-instruct
# sapi = local Windows voice; voice = the Python XTTS server at VOICE_URL
DEMO_TTS=sapi
VOICE_URL=http://127.0.0.1:8775
# spoken replies: on, off, or auto (off when the voice server runs on the CPU); each page has a voice button too
# DEMO_SPEAK=auto
# ollama = local model above; claude = Claude Code CLI on your Claude subscription. For claude, run
# "claude setup-token" as yourself and put the token below (the service can't see your own login).
DEMO_LLM=ollama
CLAUDE_EXE=$env:USERPROFILE\.local\bin\claude.exe
CLAUDE_MODEL=claude-opus-5-5
CLAUDE_EFFORT=low
CLAUDE_CONFIG_DIR_SKIPPY=$Svc\claude-config
# CLAUDE_CODE_OAUTH_TOKEN=
# Abilities (README "Abilities"): home for weather, music folders, Spotify, Home Assistant
# DEMO_HOME_PLACE=Austin, Texas
# DEMO_MUSIC_DIR=$env:USERPROFILE\Music
# SPOTIFY_CLIENT_ID=
# SPOTIFY_CLIENT_SECRET=
# HA_URL=http://homeassistant.local:8123
# HA_TOKEN=
# DEMO_PERSONA_FILE=builtin
# DEMO_ASSETS=C:\path\to\skippy-demo\assets
# Phone push when a timer/alarm/reminder goes off (ntfy app, subscribe to the same topic)
# NTFY_URL=https://ntfy.sh/pick-a-long-random-topic-name
"@ | Set-Content -Path $envFile -Encoding utf8
    Write-Host "Wrote default settings: $envFile"
}

if (-not $existing) {
    Write-Host "Creating service $Name ..."
    New-Service -Name $Name -BinaryPathName "`"$Exe`" serve" -DisplayName 'Skippy the Magnificent (SkippyNet)' `
        -Description 'SkippyNet: Skippy voice/text chat demo (web UI + Ollama). Settings: skippy.env next to Skippy.exe.' `
        -StartupType Automatic | Out-Null
    & sc.exe failure $Name reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null
} else {
    & sc.exe config $Name binPath= "`"$Exe`" serve" start= auto | Out-Null
}

Write-Host "Starting $Name ..."
Start-Service $Name
$port = (Get-Content $envFile | Where-Object { $_ -match '^\s*PORT\s*=' } | ForEach-Object { ($_ -split '=', 2)[1].Trim() } | Select-Object -Last 1)
if (-not $port) { $port = 8080 }
$ok = $false
for ($i = 0; $i -lt 30 -and -not $ok; $i++) {
    try { $h = Invoke-RestMethod "http://127.0.0.1:$port/healthz" -TimeoutSec 2; $ok = $h.ok } catch { Start-Sleep -Milliseconds 500 }
}
Get-Service $Name | Format-Table Name, Status, StartType -AutoSize | Out-Host
if ($ok) { Write-Host "Skippy is up: http://localhost:$port  (model $($h.model))"; exit 0 }
Write-Host "Service did not answer /healthz on port $port; check Event Viewer > Application (source Skippy)."
exit 1

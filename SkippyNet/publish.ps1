<#
.SYNOPSIS
  Build SkippyNet as single self-contained files: Windows x64, Linux x64 and Linux arm64 (Pi).

.DESCRIPTION
  Each output is one file with the .NET runtime, the web page and SOUL.MD inside it; nothing
  needs to be installed first. Files land in .\dist:

    Skippy-win-x64.exe     Windows 10/11 (includes the tray agent: Skippy.exe agent)
    skippy-linux-x64       64-bit Intel/AMD Linux
    skippy-linux-arm64     64-bit ARM Linux (Raspberry Pi 4/5 with a 64-bit OS)

  Put a skippy.env next to the file for settings (same variables as README.md). Files next to it
  override the built-in copies: web\ for the page, SOUL.MD for the persona.
#>
param([string[]]$Runtimes = @('win-x64', 'linux-x64', 'linux-arm64'))
$ErrorActionPreference = 'Stop'
$Root = $PSScriptRoot
$Dist = Join-Path $Root 'dist'
New-Item -ItemType Directory -Force $Dist | Out-Null
foreach ($rid in $Runtimes) {
    $tfm = if ($rid -like 'win-*') { 'net10.0-windows10.0.19041.0' } else { 'net10.0' }
    $out = Join-Path $Root "obj\dist\$rid"
    Remove-Item -Recurse -Force $out -ErrorAction SilentlyContinue
    Write-Host "Publishing $rid ($tfm) ..."
    & dotnet publish (Join-Path $Root 'SkippyNet.csproj') -c Release -f $tfm -r $rid --self-contained true `
        -p:PublishSingleFile=true -p:DebugType=none -o $out -v q
    if ($LASTEXITCODE -ne 0) { throw "publish $rid failed ($LASTEXITCODE)" }
    $src = Get-ChildItem $out -File | Where-Object { $_.Name -in 'Skippy.exe', 'Skippy' } | Select-Object -First 1
    $name = if ($rid -like 'win-*') { "Skippy-$rid.exe" } else { "skippy-$rid" }
    Copy-Item $src.FullName (Join-Path $Dist $name) -Force
    $extra = Get-ChildItem $out -File | Where-Object { $_.Name -ne $src.Name }
    if ($extra) { Write-Warning "$rid also produced: $($extra.Name -join ', ')" }
    Write-Host ("  dist\{0}  {1:N1} MB" -f $name, ((Get-Item (Join-Path $Dist $name)).Length / 1MB))
}

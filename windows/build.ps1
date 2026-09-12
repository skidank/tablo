<#
.SYNOPSIS
  Build TabloTV for Windows, natively.

.DESCRIPTION
  The macOS/Linux path is build.sh; this is the equivalent for building on the
  Windows machine itself. Requires the .NET 9 SDK, and Inno Setup 6 for the
  installer step (winget install JRSoftware.InnoSetup).

.PARAMETER Version
  Version stamped into the assembly and the installer filename.

.PARAMETER NoInstaller
  Publish only; skip compiling the installer.

.EXAMPLE
  .\build.ps1 -Version 1.0.0
#>
[CmdletBinding()]
param(
    [string]$Version = '1.0.0',
    [switch]$NoInstaller
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$publishDir = 'src/TabloTV.App/bin/publish'

# Resolve a real Python, then verify it succeeded. $ErrorActionPreference does
# not apply to native exit codes, so an unchecked call would sail past a broken
# make-icon.py and embed a stale icon while reporting success. A bare exit-code
# check is not enough either: on a stock Windows box `python` resolves to the
# WindowsApps alias stub, which always exits 9009 and would break the
# no-Python build this guard exists to permit.
# Probe each candidate rather than trusting the first that resolves: py.exe is
# machine-wide and outlives the interpreter it launches (per-user installs,
# uninstalls), so a stale launcher exits non-zero and would trip the hard throw
# below — aborting the very build the no-Python path exists to allow.
$python = $null
foreach ($name in @('py', 'python3', 'python')) {
    $cmd = Get-Command $name -ErrorAction SilentlyContinue
    if (-not $cmd -or $cmd.Source -like '*\WindowsApps\*') { continue }
    $probe = if ($cmd.Name -eq 'py.exe') { @('-3', '--version') } else { @('--version') }
    # Redirect only the success stream. `*> $null` also captures stderr, and
    # Windows PowerShell 5.1 turns a native command's redirected stderr into a
    # terminating NativeCommandError under $ErrorActionPreference='Stop' — which
    # would kill the build on exactly the stale-py.exe case this probe exists to
    # survive, and on any healthy Python that prints a notice to stderr.
    & $cmd.Source @probe > $null
    if ($LASTEXITCODE -eq 0) { $python = $cmd; break }
}

if ($python) {
    Write-Host '==> Regenerating the app icon'
    $pyArgs = if ($python.Name -eq 'py.exe') { @('-3', 'tools/make-icon.py') } else { @('tools/make-icon.py') }
    & $python.Source @pyArgs
    if ($LASTEXITCODE -ne 0) { throw 'icon generation failed' }
} else {
    Write-Host '==> Skipping icon regeneration (no Python found); using the checked-in Assets\TabloTV.ico'
}

Write-Host "==> Publishing self-contained win-x64 build (version $Version)"
if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }
dotnet publish src/TabloTV.App/TabloTV.App.csproj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:Version=$Version `
    -o $publishDir `
    --nologo
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }

if (-not (Test-Path "$publishDir/TabloTV.exe")) {
    throw 'publish did not produce TabloTV.exe'
}

if ($NoInstaller) {
    Write-Host '==> Skipping installer (-NoInstaller)'
    exit 0
}

# Inno Setup does not add itself to PATH, so check the usual install locations.
$iscc = Get-Command iscc.exe -ErrorAction SilentlyContinue
if (-not $iscc) {
    $candidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )
    $found = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $found) {
        throw "Inno Setup 6 not found. Install it with: winget install JRSoftware.InnoSetup"
    }
    $iscc = $found
} else {
    $iscc = $iscc.Source
}

Write-Host '==> Compiling the installer'
New-Item -ItemType Directory -Force -Path dist | Out-Null
& $iscc 'installer/tablotv.iss' "/DAppVersion=$Version"
if ($LASTEXITCODE -ne 0) { throw 'installer compilation failed' }

$setup = "dist/TabloTV-Setup-$Version.exe"
$size = [math]::Round((Get-Item $setup).Length / 1MB, 1)
Write-Host ''
Write-Host "Built $setup ($size MB)"

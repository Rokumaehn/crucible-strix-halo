#Requires -Version 5
# Build crucible.exe on Windows: import the Visual Studio environment, then drive
# CMake (which invokes hipcc). See CMakeLists.txt for the cache knobs.
#
#   .\build.ps1                      # release (-O3), gfx1151, C:\TheRock\build
#   .\build.ps1 -Opt 0               # fast iteration build (-O0)
#   .\build.ps1 -Arch gfx1151 -RocmPath C:\TheRock\build
[CmdletBinding()]
param(
  [string]$Arch = "gfx1151",
  [string]$RocmPath = "C:\TheRock\build",
  [string]$Hipcc = "",
  [ValidateSet(0, 1, 2, 3)][int]$Opt = 3,
  [string]$Build = "build",
  [string]$Vcvars = "C:\Program Files\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat"
)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot

if (-not (Test-Path -LiteralPath $Vcvars)) { throw "vcvars64.bat not found at $Vcvars" }
Write-Host "Importing Visual Studio environment from vcvars64 ..."
cmd /c "`"$Vcvars`" >nul 2>&1 && set" | ForEach-Object {
  if ($_ -match '^([^=]+)=(.*)$') { Set-Item -Path "Env:$($matches[1])" -Value $matches[2] }
}

# Locate cmake (Visual Studio bundles one).
$cmakeCmd = Get-Command cmake -ErrorAction SilentlyContinue
if ($cmakeCmd) {
  $cmake = $cmakeCmd.Source
} else {
  $cmake = "C:\Program Files\Microsoft Visual Studio\18\Community\Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe"
  if (-not (Test-Path -LiteralPath $cmake)) { throw "cmake not found on PATH or in Visual Studio" }
}

# Prefer Ninja (Visual Studio bundles it); fall back to NMake (always present after vcvars).
$generator = "NMake Makefiles"
$ninjaCmd = Get-Command ninja -ErrorAction SilentlyContinue
if ($ninjaCmd) {
  $ninja = $ninjaCmd.Source
} else {
  $ninja = "C:\Program Files\Microsoft Visual Studio\18\Community\Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja\ninja.exe"
  if (-not (Test-Path -LiteralPath $ninja)) { $ninja = $null }
}
if ($ninja) {
  $generator = "Ninja"
  $ninjaDir = Split-Path -Parent $ninja
  if ($env:PATH -notlike "*$ninjaDir*") { $env:PATH = "$ninjaDir;$env:PATH" }
}
Write-Host "Using CMake generator: $generator"

$configure = @("-S", $root, "-B", $Build, "-G", $generator,
               "-DROCM_PATH=$RocmPath", "-DTARGET_ARCH=$Arch", "-DOPT_LEVEL=$Opt")
if ($Hipcc) { $configure += "-DHIPCC=$Hipcc" }

& $cmake @configure
if ($LASTEXITCODE) { throw "cmake configure failed ($LASTEXITCODE)" }

& $cmake --build $Build
if ($LASTEXITCODE) { throw "build failed ($LASTEXITCODE)" }

$exe = Join-Path (Resolve-Path -LiteralPath $Build).Path "crucible.exe"
Write-Host ""
Write-Host "Built: $exe"

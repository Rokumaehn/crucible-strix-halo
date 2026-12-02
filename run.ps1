#Requires -Version 5
# Run crucible.exe with the ROCm runtime DLLs (amdhip64_*.dll) on PATH.
# Any arguments are forwarded to the engine, e.g.:
#   .\run.ps1 gen C:\models\ckpt --ids 1,2,3
#   .\run.ps1 serve C:\models\ckpt --ctx 4096
[CmdletBinding()]
param(
  [string]$RocmBin = "C:\TheRock\build\bin",
  [string]$Build = "build",
  [Parameter(ValueFromRemainingArguments = $true)][string[]]$EngineArgs
)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot

$exe = Join-Path $root (Join-Path $Build "crucible.exe")
if (-not (Test-Path -LiteralPath $exe)) { throw "crucible.exe not found at $exe; run build.ps1 first" }
if (-not (Test-Path -LiteralPath $RocmBin)) { throw "ROCm bin not found at $RocmBin" }

$env:PATH = "$RocmBin;$env:PATH"
& $exe @EngineArgs

#Requires -Version 5
# Run the .NET OpenAI server console app on the target. The server launches crucible.exe itself
# over NDJSON, so this script only sets the engine's runtime PATH and the CRUCIBLE_* config, then
# execs the server. Mirrors run.ps1 (which runs the engine directly).
#   .\run-server.ps1 -Ckpt C:\models\exl33
#   .\run-server.ps1 -Ckpt C:\models\exl33 -Ctx 32768          # smaller context for a first smoke
#   .\run-server.ps1 -Ckpt C:\models\exl33 -Dev                # dotnet run instead of the published exe
[CmdletBinding()]
param(
  [Parameter(Mandatory)][string]$Ckpt,
  [string]$Exe = "build\crucible.exe",
  [string]$RocmBin = "C:\TheRock\build\bin",
  [int]$Ctx = 262144,
  [string]$Model = "qwen",
  [string]$Url = "http://0.0.0.0:8790",
  [string]$Tokenizer = "C:\qwen\tokenizer.json",
  [string]$Template = "C:\qwen\chat_template.jinja",
  [string]$Out = "publish\server",
  [switch]$Dev
)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot

$engineExe = Join-Path $root $Exe
if (-not (Test-Path -LiteralPath $engineExe)) { throw "crucible.exe not found at $engineExe; run build.ps1 first" }
if (-not (Test-Path -LiteralPath $RocmBin)) { throw "ROCm bin not found at $RocmBin" }
if (-not (Test-Path -LiteralPath $Ckpt)) { throw "checkpoint not found at $Ckpt" }
if (-not (Test-Path -LiteralPath $Tokenizer)) { throw "tokenizer not found at $Tokenizer" }
if (-not (Test-Path -LiteralPath $Template)) { throw "chat template not found at $Template" }

# The engine needs the ROCm runtime DLLs (amdhip64_*.dll) on PATH; the server inherits this PATH.
$env:PATH = "$RocmBin;$env:PATH"
$env:CRUCIBLE_CKPT = $Ckpt
$env:CRUCIBLE_EXE = $engineExe          # absolute path: the server sets no working directory
$env:CRUCIBLE_CTX = "$Ctx"
$env:CRUCIBLE_MODEL = $Model
$env:CRUCIBLE_URL = $Url
$env:CRUCIBLE_QWEN_TOKENIZER = $Tokenizer
$env:CRUCIBLE_QWEN_TEMPLATE = $Template

if ($Dev) {
  & dotnet run --project (Join-Path $root "dotnet\src\Server.Http\Server.Http.csproj") -c Release
} else {
  $server = Join-Path (Join-Path $root $Out) "Server.Http.exe"
  if (-not (Test-Path -LiteralPath $server)) { throw "server not found at $server; run publish-server.ps1 first (or use -Dev)" }
  & $server
}

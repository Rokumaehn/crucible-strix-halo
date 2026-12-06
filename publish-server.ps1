#Requires -Version 5
# Publish the .NET OpenAI server as a win-x64 console app.
# Default is framework-dependent (needs the .NET 10 + ASP.NET Core 10 runtime on the target box).
# Pass -SelfContained to bundle the runtime (no .NET install needed on the target).
# The win-x64 RID pulls the Tokenizers.DotNet native runtime into the output.
#   .\publish-server.ps1
#   .\publish-server.ps1 -SelfContained -Out publish\server
[CmdletBinding()]
param(
  [string]$Out = "publish\server",
  [switch]$SelfContained,
  [ValidateSet("Release", "Debug")][string]$Configuration = "Release"
)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot

$project = Join-Path $root "dotnet\src\Server.Http\Server.Http.csproj"
if (-not (Test-Path -LiteralPath $project)) { throw "project not found at $project" }

$outPath = Join-Path $root $Out
$pack = @("publish", $project, "-c", $Configuration, "-r", "win-x64", "-o", $outPath,
          "--self-contained", $(if ($SelfContained) { "true" } else { "false" }))

& dotnet @pack
if ($LASTEXITCODE) { throw "publish failed ($LASTEXITCODE)" }

$exe = Join-Path $outPath "Server.Http.exe"
Write-Host ""
Write-Host "Published console app: $exe"
Write-Host "Run it on the target with: .\run-server.ps1 -Ckpt C:\models\exl33"

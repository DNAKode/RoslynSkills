param(
    [string]$InstallRoot = "",
    [string]$Configuration = "Release",
    [string]$Runtime = "",
    [switch]$SkipNativeAot,
    [switch]$RunTests
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

function Invoke-Dotnet {
    param(
        [Parameter(Mandatory = $true)][string]$WorkingDirectory,
        [Parameter(Mandatory = $true)][string[]]$Arguments
    )

    Push-Location $WorkingDirectory
    try {
        & dotnet @Arguments
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet command failed: dotnet $($Arguments -join ' ')"
        }
    } finally {
        Pop-Location
    }
}

$isWindowsHost = ($env:OS -eq "Windows_NT")
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path

if ([string]::IsNullOrWhiteSpace($InstallRoot)) {
    if ($isWindowsHost) {
        $InstallRoot = Join-Path $env:LOCALAPPDATA "RoslynSkills"
    } elseif (-not [string]::IsNullOrWhiteSpace($env:XDG_DATA_HOME)) {
        $InstallRoot = Join-Path $env:XDG_DATA_HOME "RoslynSkills"
    } else {
        $InstallRoot = Join-Path $HOME ".local/share/RoslynSkills"
    }
} elseif (-not [System.IO.Path]::IsPathRooted($InstallRoot)) {
    $InstallRoot = Join-Path $repoRoot $InstallRoot
}

if ([string]::IsNullOrWhiteSpace($Runtime)) {
    $Runtime = [System.Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
}

$binDir = Join-Path $InstallRoot "bin"
$engineDir = Join-Path $InstallRoot "engine"
New-Item -ItemType Directory -Force -Path $binDir, $engineDir | Out-Null
$InstallRoot = (Resolve-Path $InstallRoot).Path
$binDir = (Resolve-Path $binDir).Path
$engineDir = (Resolve-Path $engineDir).Path

$solutionPath = Join-Path $repoRoot "RoslynSkills.slnx"
$mcpProjectPath = Join-Path $repoRoot "src\RoslynSkills.McpServer\RoslynSkills.McpServer.csproj"
$fastClientProjectPath = Join-Path $repoRoot "src\RoslynSkills.FastClient\RoslynSkills.FastClient.csproj"

if ($RunTests) {
    Write-Host "Running tests ($Configuration)..."
    Invoke-Dotnet -WorkingDirectory $repoRoot -Arguments @("test", $solutionPath, "-c", $Configuration, "--nologo")
}

Write-Host "Publishing shared managed engine (McpServer + Cli + WorkspaceHost) -> $engineDir"
Invoke-Dotnet -WorkingDirectory $repoRoot -Arguments @(
    "publish", $mcpProjectPath,
    "-c", $Configuration,
    "-o", $engineDir,
    "--nologo"
)

if (-not $SkipNativeAot) {
    Write-Host "Publishing NativeAOT roscli ($Runtime) -> $binDir"
    Invoke-Dotnet -WorkingDirectory $repoRoot -Arguments @(
        "publish", $fastClientProjectPath,
        "-c", $Configuration,
        "-r", $Runtime,
        "-p:PublishAot=true",
        "-o", $binDir,
        "--nologo"
    )
} else {
    Write-Host "Skipping NativeAOT; installing thin roscli wrapper -> $binDir"
    $roscliCmd = @"
@echo off
setlocal
set "SCRIPT_DIR=%~dp0"
dotnet "%SCRIPT_DIR%..\engine\RoslynSkills.Cli.dll" %*
set "EXIT_CODE=%ERRORLEVEL%"
endlocal & exit /b %EXIT_CODE%
"@
    $roscliSh = @'
#!/usr/bin/env bash
set -euo pipefail
script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
exec dotnet "$script_dir/../engine/RoslynSkills.Cli.dll" "$@"
'@
    Set-Content -Path (Join-Path $binDir "roscli.cmd") -Value $roscliCmd -NoNewline
    Set-Content -Path (Join-Path $binDir "roscli") -Value $roscliSh -NoNewline
    if (-not $isWindowsHost) {
        & chmod +x (Join-Path $binDir "roscli")
    }
}

$mcpCmd = @"
@echo off
setlocal
set "SCRIPT_DIR=%~dp0"
if "%~1"=="" (
    dotnet "%SCRIPT_DIR%..\engine\RoslynSkills.McpServer.dll" --mode slim
) else (
    dotnet "%SCRIPT_DIR%..\engine\RoslynSkills.McpServer.dll" %*
)
set "EXIT_CODE=%ERRORLEVEL%"
endlocal & exit /b %EXIT_CODE%
"@

$mcpSh = @'
#!/usr/bin/env bash
set -euo pipefail
script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
if [[ $# -eq 0 ]]; then
  exec dotnet "$script_dir/../engine/RoslynSkills.McpServer.dll" --mode slim
else
  exec dotnet "$script_dir/../engine/RoslynSkills.McpServer.dll" "$@"
fi
'@

Set-Content -Path (Join-Path $binDir "roslyn-mcp.cmd") -Value $mcpCmd -NoNewline
Set-Content -Path (Join-Path $binDir "roslyn-mcp") -Value $mcpSh -NoNewline
if (-not $isWindowsHost) {
    & chmod +x (Join-Path $binDir "roslyn-mcp")
}

$mcpDll = Join-Path $engineDir "RoslynSkills.McpServer.dll"
$cliDll = Join-Path $engineDir "RoslynSkills.Cli.dll"
$roscliExe = if ($isWindowsHost) { Join-Path $binDir "roscli.exe" } else { Join-Path $binDir "roscli" }

Write-Host ""
Write-Host "Installed RoslynSkills layout:"
Write-Host "  bin/    : $binDir"
Write-Host "  engine/ : $engineDir"
Write-Host ""

Write-Host "Versions:"
$mcpVersionOut = & dotnet $mcpDll --version
Write-Host "  MCP : $mcpVersionOut"
if (Test-Path $roscliExe) {
    $cliVersionOut = & $roscliExe --version
    Write-Host "  CLI : $cliVersionOut"
} else {
    $cliVersionOut = & dotnet $cliDll --version
    Write-Host "  CLI : $cliVersionOut"
}

$pathEntries = ($env:PATH -split [System.IO.Path]::PathSeparator) | ForEach-Object { $_.TrimEnd('\', '/') }
$normalizedBin = $binDir.TrimEnd('\', '/')
$onPath = $pathEntries | Where-Object { $_.Equals($normalizedBin, [System.StringComparison]::OrdinalIgnoreCase) }
if (-not $onPath) {
    Write-Host ""
    Write-Host "Add to PATH to invoke 'roscli' and 'roslyn-mcp' from anywhere:"
    Write-Host "  $binDir"
}

Write-Host ""
Write-Host "MCP server configuration (--mode slim):"
Write-Host "  command : dotnet"
Write-Host "  args    : [""$mcpDll"", ""--mode"", ""slim""]"

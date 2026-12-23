<#
.SYNOPSIS
    Starts the rserver Wiki locally on Windows using the .NET 10 SDK and a local SQLite database.

.DESCRIPTION
    Runs the full ASP.NET Core 10 wiki locally at http://127.0.0.1:<Port>/wiki with zero cloud credentials.
    Optionally imports a downloaded cloud ZIP snapshot (-ImportZip) before starting so you can view, search,
    edit Markdown, manage attachments, and later export changes to sync back to https://rserver.cloud.run/wiki.

.EXAMPLE
    .\scripts\run-offline.ps1

.EXAMPLE
    .\scripts\run-offline.ps1 -ImportZip "C:\Users\radu\Downloads\rserver-wiki-export-20261223.zip"
#>
param(
    [string]$ImportZip = "",
    [int]$Port = 5080,
    [string]$DbPath = ".\data\rserver-wiki.db",
    [switch]$NoBrowser
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        Write-Error ".NET 10 SDK was not found on PATH. Install .NET 10 SDK from https://dotnet.microsoft.com/download/dotnet/10.0 and try again."
    }

    $argsList = @(
        "run",
        "--project", "src\RServer.Web\RServer.Web.csproj",
        "--",
        "--offline",
        "--sqlite-path", $DbPath,
        "--port", $Port.ToString()
    )

    if (-not [string]::IsNullOrWhiteSpace($ImportZip)) {
        $resolvedZip = (Resolve-Path $ImportZip).Path
        $argsList += @("--import-zip", $resolvedZip)
        Write-Host "Will import ZIP snapshot: $resolvedZip" -ForegroundColor Cyan
    }

    $url = "http://127.0.0.1:$Port/wiki"
    Write-Host "Starting rserver Wiki (Offline Mode) at $url" -ForegroundColor Green
    Write-Host "Local SQLite database: $DbPath" -ForegroundColor DarkGray
    Write-Host "Press Ctrl+C to stop." -ForegroundColor DarkGray

    if (-not $NoBrowser) {
        Start-Job -ScriptBlock {
            param($targetUrl)
            Start-Sleep -Seconds 2
            Start-Process $targetUrl
        } -ArgumentList $url | Out-Null
    }

    & dotnet @argsList
}
finally {
    Pop-Location
}

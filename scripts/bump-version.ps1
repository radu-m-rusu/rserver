<#
.SYNOPSIS
    Updates <PrNumber> in src/RServer.Web/RServer.Web.csproj to the specified PR number (or auto-increments by 1).
#>
param(
    [int]$PrNumber = 0
)

$ErrorActionPreference = "Stop"
$csprojPath = Join-Path (Split-Path -Parent $PSScriptRoot) "src\RServer.Web\RServer.Web.csproj"
$content = Get-Content -Path $csprojPath -Raw

if ($content -notmatch '<PrNumber>(\d+)</PrNumber>') {
    Write-Error "Could not find <PrNumber> element in $csprojPath"
}

$current = [int]$Matches[1]
$next = if ($PrNumber -gt 0) { $PrNumber } else { $current + 1 }

$updated = [regex]::Replace($content, '<PrNumber>\d+</PrNumber>', "<PrNumber>$next</PrNumber>")
Set-Content -Path $csprojPath -Value $updated -NoNewline
Write-Host "Updated PrNumber in RServer.Web.csproj: $current -> $next" -ForegroundColor Green

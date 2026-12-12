<#
.SYNOPSIS
  Builds and installs the Revit add-in for one Revit year, and publishes the MCP server.
.EXAMPLE
  ./scripts/deploy.ps1                 # Revit 2026
  ./scripts/deploy.ps1 -RevitVersion 2027
#>
param(
    [ValidateSet("2025", "2026", "2027")] [string] $RevitVersion = "2026",
    [string] $Configuration = "Release"
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

if (Get-Process -Name Revit -ErrorAction SilentlyContinue) {
    throw "Revit is running and locks the add-in files. Close Revit, then run this again."
}

Write-Host "Building the add-in for Revit $RevitVersion..."
dotnet build "$root/src/RevitWrite.Addin" -c $Configuration "-p:RevitVersion=$RevitVersion"
if ($LASTEXITCODE -ne 0) { throw "Add-in build failed." }
$framework = if ($RevitVersion -eq "2027") { "net10.0-windows" } else { "net8.0-windows" }
$built = Join-Path $root "src/RevitWrite.Addin/bin/$Configuration/$framework"

$addins = Join-Path $env:APPDATA "Autodesk\Revit\Addins\$RevitVersion"
$dest = Join-Path $addins "RevitWriteMcp"
New-Item -ItemType Directory -Force $dest | Out-Null
Get-ChildItem $built -File | Where-Object Name -ne "RevitWrite.addin" | Copy-Item -Destination $dest -Force
Copy-Item (Join-Path $built "RevitWrite.addin") $addins -Force
Write-Host "Add-in installed in $dest"

Write-Host "Publishing the MCP server (self-contained, no .NET install needed)..."
$server = Join-Path $root "dist\server"
dotnet publish "$root/src/RevitWrite.McpServer" -c $Configuration -r win-x64 --self-contained true -p:PublishSingleFile=true -o $server
if ($LASTEXITCODE -ne 0) { throw "MCP server publish failed." }
$exe = Join-Path $server "revit-write-mcp.exe"

Write-Host ""
Write-Host "Done. Start Revit $RevitVersion; the add-in starts with it (allow it if Revit asks)."
Write-Host "Register the MCP server:"
Write-Host "  Claude Code:    claude mcp add revit-write -- `"$exe`""
Write-Host "  Claude Desktop: add to claude_desktop_config.json under mcpServers:"
Write-Host ("    `"revit-write`": { `"command`": `"" + ($exe -replace '\\', '\\') + "`" }")

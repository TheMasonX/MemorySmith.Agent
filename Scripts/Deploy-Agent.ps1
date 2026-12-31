#Requires -Version 7.0
<#
.SYNOPSIS
Publishes the agent and dashboard and (re)starts them from artifacts/Agent.

.DESCRIPTION
A running agent is closed through its own shut down endpoint first, so the bot
leaves the server and the Mineflayer adapter exits cleanly. The script never
kills a process. Logs, activity history and the wiki cache in the deployment
folder are kept.

.PARAMETER NoBuild
Start the existing publish output without publishing again.
#>
param(
    [string]$Url = 'http://localhost:54541',
    [ValidateRange(1,65535)][int]$MinecraftPort = 4242,
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$StopTimeoutSeconds = 30
$StartTimeoutSeconds = 60

$repoRoot = Split-Path $PSScriptRoot -Parent
$deployDir = Join-Path $repoRoot 'artifacts/Agent'
$appDll = Join-Path $deployDir 'WebUI.Blazor.dll'
$adapterScript = Join-Path $repoRoot 'MineflayerAdapter/index.js'

function Test-AgentUp {
    try { $null = Invoke-RestMethod "$Url/health" -TimeoutSec 2; return $true }
    catch { return $false }
}

function Get-DeployedProcess {
    Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" |
        Where-Object { $_.CommandLine -and $_.CommandLine.Contains($appDll) }
}

if (Test-AgentUp) {
    Write-Host "Shutting down the agent at $Url"
    Invoke-RestMethod "$Url/api/agent/shutdown" -Method Post -TimeoutSec $StopTimeoutSeconds | Out-Host
}

$deadline = (Get-Date).AddSeconds($StopTimeoutSeconds)
while ((Test-AgentUp) -or (Get-DeployedProcess)) {
    if ((Get-Date) -gt $deadline) {
        throw "The agent is still running after $StopTimeoutSeconds s. Close it, then run this script again."
    }
    Start-Sleep -Milliseconds 500
}

if (-not $NoBuild) {
    & dotnet publish (Join-Path $repoRoot 'WebUI.Blazor') -c Release -o $deployDir --nologo | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }
}
if (-not (Test-Path $appDll)) { throw "No publish output at $deployDir. Run without -NoBuild." }

$arguments = @(
    "`"$appDll`""
    '--urls', $Url
    "--Agent:Minecraft:ServerPort=$MinecraftPort"
    "`"--Agent:Minecraft:NodeScriptPath=$adapterScript`""
)
$agent = Start-Process dotnet -ArgumentList $arguments -WorkingDirectory $deployDir -WindowStyle Hidden -PassThru

$deadline = (Get-Date).AddSeconds($StartTimeoutSeconds)
while (-not (Test-AgentUp)) {
    if ($agent.HasExited -or (Get-Date) -gt $deadline) {
        throw "The agent did not come up. See the logs in $deployDir/logs."
    }
    Start-Sleep -Seconds 1
}
Write-Host "Agent running (PID $($agent.Id)). Dashboard: $Url"

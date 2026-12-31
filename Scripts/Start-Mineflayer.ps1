param(
    [ValidateRange(1,65535)][int]$Port = 4242,
    [string]$ServerHost = 'localhost'
)

$env:MC_HOST = $ServerHost
$env:MC_PORT = $Port
$env:WS_PORT = 3000
$env:MC_USERNAME = 'Leo'
$mutex = [System.Threading.Mutex]::new($false, "MemorySmith.Agent.MineflayerAdapter.WS.$env:WS_PORT")
$hasMutex = $false
try {
	$hasMutex = $mutex.WaitOne(0)
	if (-not $hasMutex) {
		Write-Warning "Mineflayer adapter is already running for WebSocket port $env:WS_PORT. Reusing the existing instance."
		exit 0
	}
	node (Join-Path $PSScriptRoot '../MineflayerAdapter/index.js')
}
finally {
	if ($hasMutex) { $mutex.ReleaseMutex() }
	$mutex.Dispose()
}
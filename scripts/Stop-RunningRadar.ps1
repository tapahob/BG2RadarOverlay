$ErrorActionPreference = 'Stop'
$sessionId = (Get-Process -Id $PID).SessionId

foreach ($radar in [System.Diagnostics.Process]::GetProcessesByName('BG Radar Overlay')) {
    try {
        if ($radar.HasExited -or $radar.SessionId -ne $sessionId) { continue }
        Write-Host "Closing BG Radar Overlay (PID $($radar.Id))..."

        # Use the same shutdown signal as RadarInstance.Stop, including its legacy fallback.
        $stop = $null
        if ([System.Threading.EventWaitHandle]::TryOpenExisting("Local\BG2Radar.Companion.Stop.$($radar.Id)", [ref]$stop)) {
            try { [void]$stop.Set() } finally { $stop.Dispose() }
        } else {
            [void]$radar.CloseMainWindow()
        }

        if (!$radar.WaitForExit(3000)) {
            $radar.Kill()
            if (!$radar.WaitForExit(5000)) {
                throw "BG Radar Overlay (PID $($radar.Id)) did not exit."
            }
        }
    } catch {
        # It may have exited between discovery and the shutdown request.
        if (!$radar.HasExited) { throw }
    } finally {
        $radar.Dispose()
    }
}

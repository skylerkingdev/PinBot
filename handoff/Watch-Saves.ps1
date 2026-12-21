# Read-only. Records, with millisecond times, what PinBot's option D relies on:
#   - every write to a .nv file in the given score folders (as Windows reports it),
#   - every VPinball* process that opens or closes,
#   - every new line in VPX's own log.
# It changes nothing and starts nothing. Stop it with Ctrl+C. The record is the file named at the start.
#
#   powershell -ExecutionPolicy Bypass -File Watch-Saves.ps1 -NvramDir "C:\path\to\PinMAME\nvram"[,"second folder"]
param(
    [Parameter(Mandatory)][string[]]$NvramDir,
    [string]$VpxLog = (Join-Path $env:APPDATA 'VPinballX\10.9\vpinball.log'),
    [string]$Out = (Join-Path ([Environment]::GetFolderPath('Desktop')) ("pinbot-saves-{0:yyyyMMdd-HHmmss}.txt" -f (Get-Date)))
)
$ErrorActionPreference = 'Stop'
function Write-Record([string]$text) {
    $line = "{0:HH:mm:ss.fff}  {1}" -f (Get-Date), $text
    Add-Content -LiteralPath $Out -Value $line -Encoding UTF8
    Write-Host $line
}
$queue = [System.Collections.Concurrent.ConcurrentQueue[string]]::new()
$watchers = foreach ($dir in $NvramDir) {
    if (-not (Test-Path -LiteralPath $dir)) { throw "not found: $dir" }
    $w = [IO.FileSystemWatcher]::new($dir, '*.nv')
    $w.NotifyFilter = [IO.NotifyFilters]'FileName, LastWrite, Size'
    $action = {
        $p = $Event.SourceEventArgs.FullPath
        $len = '?'; $mt = '?'
        try { $f = [IO.FileInfo]::new($p); $len = $f.Length; $mt = $f.LastWriteTime.ToString('HH:mm:ss.fff') } catch { }
        $Event.MessageData.Enqueue(("{0:HH:mm:ss.fff}  NV {1,-8} {2}  size={3} written={4}" -f $Event.TimeGenerated, $Event.SourceEventArgs.ChangeType, $p, $len, $mt))
    }
    foreach ($name in 'Created', 'Changed', 'Renamed') { Register-ObjectEvent -InputObject $w -EventName $name -Action $action -MessageData $queue | Out-Null }
    $w.EnableRaisingEvents = $true
    $w
}
Write-Record "watching: $($NvramDir -join ' | ')   VPX log: $VpxLog   record: $Out"
$known = @{}
$logAt = if (Test-Path -LiteralPath $VpxLog) { (Get-Item -LiteralPath $VpxLog).Length } else { 0 }
try {
    while ($true) {
        $line = $null
        while ($queue.TryDequeue([ref]$line)) { Add-Content -LiteralPath $Out -Value $line -Encoding UTF8; Write-Host $line }
        $now = @{}
        foreach ($p in Get-Process -Name 'VPinball*' -ErrorAction SilentlyContinue) { $now[$p.Id] = $p.ProcessName }
        foreach ($id in $now.Keys) { if (-not $known.ContainsKey($id)) { Write-Record "VPX OPEN   pid=$id $($now[$id])" } }
        foreach ($id in @($known.Keys)) { if (-not $now.ContainsKey($id)) { Write-Record "VPX CLOSED pid=$id" } }
        $known = $now
        if (Test-Path -LiteralPath $VpxLog) {
            $len = (Get-Item -LiteralPath $VpxLog).Length
            if ($len -lt $logAt) { $logAt = 0 }   # VPX started a new log
            if ($len -gt $logAt) {
                $fs = [IO.FileStream]::new($VpxLog, 'Open', 'Read', 'ReadWrite, Delete')
                try {
                    [void]$fs.Seek($logAt, 'Begin')
                    $text = [IO.StreamReader]::new($fs).ReadToEnd()
                } finally { $fs.Dispose() }
                $logAt = $len
                foreach ($l in ($text -split "`r?`n")) { if ($l.Trim()) { Write-Record "LOG  $l" } }
            }
        }
        Start-Sleep -Milliseconds 100
    }
}
finally {
    foreach ($w in $watchers) { $w.Dispose() }
    Get-EventSubscriber | Unregister-Event
}

# Cold-start and memory benchmark for 50k clipboard cards.
#   powershell -File scripts\bench-large.ps1 -Exe D:\path\to\shengyi-portable.exe
# LOCALAPPDATA is redirected to an isolated temp directory; real history is untouched.
# Quit any running shengyi first: the app uses a Local\shengyi.SingleInstance mutex.
param(
    [int]$Count = 50000,
    [string]$Exe,
    [switch]$KeepData
)

$ErrorActionPreference = 'Stop'

if (-not $Exe) { $Exe = Join-Path (Join-Path $PSScriptRoot '..') 'dist\shengyi-0.15.0-portable.exe' }
if (-not (Test-Path $Exe)) { throw "Executable not found: $Exe" }
if (Get-Process shengyi -ErrorAction SilentlyContinue) { throw 'Quit the running shengyi instance first.' }

$work = Join-Path $env:TEMP ('shengyi-bench-' + [guid]::NewGuid().ToString('N'))
$local = Join-Path $work 'LocalAppData'
$data = Join-Path $local 'shengyi'
New-Item -ItemType Directory -Path $data -Force | Out-Null

# Hand-build JSON: ConvertTo-Json on 50k objects would dominate the measurement.
$sb = [System.Text.StringBuilder]::new()
[void]$sb.Append('[')
for ($i = 0; $i -lt $Count; $i++) {
    if ($i -gt 0) { [void]$sb.Append(',') }
    $id = 'bench' + $i.ToString('D6')
    $text = "sample text $i project alpha 13800138000 pinyin zhoubao"
    [void]$sb.Append('{"Id":"').Append($id).Append('","Kind":0,"Text":"').Append($text)
    [void]$sb.Append('","Time":"2026-01-01T00:00:00","Hash":"","TotalUses":0}')
}
[void]$sb.Append(']')
[IO.File]::WriteAllText((Join-Path $data 'clips.json'), $sb.ToString(), [Text.UTF8Encoding]::new($false))

$oldLocal = $env:LOCALAPPDATA
$env:LOCALAPPDATA = $local
$proc = $null
try {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $proc = Start-Process -FilePath $Exe -PassThru
    while ($sw.Elapsed.TotalSeconds -lt 30 -and -not $proc.MainWindowHandle) {
        Start-Sleep -Milliseconds 100
        $proc.Refresh()
    }
    $sw.Stop()
    if (-not $proc.MainWindowHandle) { throw 'Startup timeout: no main window within 30 s' }
    $proc.Refresh()
    'Cards       : {0}' -f $Count
    'Cold start  : {0:N2} s' -f $sw.Elapsed.TotalSeconds
    'Working set : {0:N1} MB' -f ($proc.WorkingSet64 / 1MB)
    'Private     : {0:N1} MB' -f ($proc.PrivateMemorySize64 / 1MB)
    'Threads     : {0} / {1}' -f $proc.Threads.Count, $proc.HandleCount
    'Data file   : {0:N1} MB' -f ((Get-Item (Join-Path $data 'clips.json')).Length / 1MB)
}
finally {
    if ($proc -and -not $proc.HasExited) { Stop-Process -Id $proc.Id -Force }
    $env:LOCALAPPDATA = $oldLocal
    if (-not $KeepData) {
        try { Remove-Item -LiteralPath $work -Recurse -Force } catch { }
    } else {
        'Kept data at: {0}' -f $work
    }
}

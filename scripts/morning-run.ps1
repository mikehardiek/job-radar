<#
The morning run: `jobradar run --trigger schedule`, appending its output to <LogDir>\morning-<yyyy-MM-dd>.log.
A run that does not import the day's snapshot (it failed, the snapshot is not published yet, it was already imported,
or another run holds the lock) is tried again at the next check time on the clock: every -RetryWaitSeconds (default 15
minutes) counted from midnight, so 10:00, 10:15, 10:30 and so on. The last check is the one at -StopAt (default 14:00);
the first try always runs, even when the task starts after -StopAt. Exits 0 when a run imported the snapshot (output
"run succeeded"), else 1. Dot-sourced, it only defines Get-JrNextSlot.
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)][string]$WorkerExe,
  [Parameter(Mandatory)][string]$LogDir,
  [ValidateRange(0, 86400)][int]$RetryWaitSeconds = 900,
  [string]$StopAt = '14:00'
)
# Not 'Stop': under Windows PowerShell, stderr redirected with 2>&1 would end the script.
$ErrorActionPreference = 'Continue'

# The first check time after $Now: the next multiple of $Seconds since midnight ($Now itself when $Seconds is 0).
function Get-JrNextSlot([datetime]$Now, [int]$Seconds) {
  if ($Seconds -le 0) { return $Now }
  $step = [TimeSpan]::FromSeconds($Seconds).Ticks
  $into = ($Now - $Now.Date).Ticks
  return $Now.Date.AddTicks(([Math]::Floor($into / $step) + 1) * $step)
}

if ($MyInvocation.InvocationName -eq '.') { return }

$stopTime = [TimeSpan]::Zero
if (-not [TimeSpan]::TryParse($StopAt, [ref]$stopTime) -or $stopTime -lt [TimeSpan]::Zero -or $stopTime -ge [TimeSpan]::FromHours(24)) {
  throw "-StopAt '$StopAt' is not a time of day such as 14:00."
}
$stop = (Get-Date).Date.Add($stopTime)

New-Item -ItemType Directory -Force $LogDir | Out-Null
$log = Join-Path $LogDir ('morning-' + (Get-Date -Format 'yyyy-MM-dd') + '.log')
function Write-JrLog([string[]]$Lines) { $Lines | Out-File -FilePath $log -Append -Encoding utf8 }

for ($try = 1; ; $try++) {
  Write-JrLog "$(Get-Date -Format s) Try $try."
  $out = @(& $WorkerExe run --trigger schedule 2>&1 | ForEach-Object { "$_" })
  $code = $LASTEXITCODE
  Write-JrLog $out
  if ($code -eq 0 -and @($out | Where-Object { $_ -match '^run succeeded' }).Count -gt 0) { exit 0 }
  Write-JrLog "$(Get-Date -Format s) Did not import the snapshot (exit code $code)."

  $next = Get-JrNextSlot (Get-Date) $RetryWaitSeconds
  if ($next -gt $stop) {
    Write-JrLog "$(Get-Date -Format s) Giving up for today: the next check would be after $($stop.ToString('HH:mm'))."
    exit 1
  }
  Write-JrLog "$(Get-Date -Format s) Next try at $($next.ToString('HH:mm:ss'))."
  $wait = $next - (Get-Date)
  if ($wait -gt [TimeSpan]::Zero) { Start-Sleep -Milliseconds ([int][Math]::Ceiling($wait.TotalMilliseconds)) }
}

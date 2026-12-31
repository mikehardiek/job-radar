<#
Registers (or with -Uninstall removes) the four Windows scheduled tasks for the current user:
  JobRadar Nightly  daily at -NightlyAt (02:00), once: jobradar run --trigger schedule
  JobRadar Morning  daily at -MorningAt (10:00), through morning-run.ps1: the same run, tried again every 15 minutes
                    until -MorningUntil (14:00) while it does not import a snapshot
  JobRadar Backup   daily at -BackupAt (04:00): backup export, keep the newest 14
The day's upstream snapshot is stamped 14:30 UTC and finishes publishing some time after: the morning run imports it,
and the night run imports the previous day's snapshot only when every morning try missed it.
  JobRadar Web      at logon and every minute (skipped while running): JobRadar.Api.exe
The tasks run only while the user is logged on (the API key comes from user secrets).
Each task starts through `conhost.exe --headless`, so no console window opens at logon or at night (a visible
console could be closed by accident, stopping the web app). Without conhost the tasks start directly, with a warning.
-TailnetHost appends that exact host to AllowedHosts in <AppDir>\api\appsettings.json.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
  [string]$AppDir = (Join-Path $env:LOCALAPPDATA 'job-radar\app'),
  [string]$BackupDir,
  [string]$NightlyAt = '02:00',
  [string]$MorningAt = '10:00',
  [string]$MorningUntil = '14:00',
  [string]$BackupAt = '04:00',
  [string]$LogDir = (Join-Path $env:LOCALAPPDATA 'job-radar\logs'),
  [string]$TailnetHost,
  [switch]$Uninstall
)
$ErrorActionPreference = 'Stop'

$taskNames = 'JobRadar Nightly', 'JobRadar Morning', 'JobRadar Backup', 'JobRadar Web'

# Wrapped so tests can replace it.
if (-not (Test-Path function:Get-JrStandbyIdleText)) {
  function Get-JrStandbyIdleText { (powercfg /query SCHEME_CURRENT SUB_SLEEP STANDBYIDLE) -join "`n" }
}

# Wrapped so tests can replace it: the headless console host, or nothing when this Windows has none.
if (-not (Test-Path function:Get-JrConhostPath)) {
  function Get-JrConhostPath {
    $p = Join-Path $env:SystemRoot 'System32\conhost.exe'
    if (Test-Path -LiteralPath $p) { $p }
  }
}

# Registration goes through this wrapper so tests can replace it (the real cmdlet's typed
# parameters reject test doubles).
if (-not (Test-Path function:Register-JrTask)) {
  function Register-JrTask {
    param($Name, $Action, $Trigger, $Settings, $Principal, $Description)
    Register-ScheduledTask -TaskName $Name -Action $Action -Trigger $Trigger -Settings $Settings `
      -Principal $Principal -Description $Description -Force | Out-Null
  }
}

if ($Uninstall) {
  foreach ($n in $taskNames) {
    if ($PSCmdlet.ShouldProcess($n, 'Unregister scheduled task')) {
      try { Unregister-ScheduledTask -TaskName $n -Confirm:$false -ErrorAction Stop }
      catch { Write-Verbose "Task '$n' was not registered: $($_.Exception.Message)" }
    }
  }
  return
}

if (-not $BackupDir) { throw '-BackupDir is required unless -Uninstall is given.' }
$time = [TimeSpan]::Zero
if (-not [TimeSpan]::TryParse($NightlyAt, [ref]$time) -or $time -lt [TimeSpan]::Zero -or $time -ge [TimeSpan]::FromHours(24)) {
  throw "-NightlyAt '$NightlyAt' is not a time of day such as 02:00."
}
$morningTime = [TimeSpan]::Zero
if (-not [TimeSpan]::TryParse($MorningAt, [ref]$morningTime) -or $morningTime -lt [TimeSpan]::Zero -or $morningTime -ge [TimeSpan]::FromHours(24)) {
  throw "-MorningAt '$MorningAt' is not a time of day such as 10:00."
}
$morningStop = [TimeSpan]::Zero
if (-not [TimeSpan]::TryParse($MorningUntil, [ref]$morningStop) -or $morningStop -le $morningTime -or $morningStop -ge [TimeSpan]::FromHours(24)) {
  throw "-MorningUntil '$MorningUntil' must be a time of day after -MorningAt ($MorningAt), such as 14:00."
}
$backupTime = [TimeSpan]::Zero
if (-not [TimeSpan]::TryParse($BackupAt, [ref]$backupTime) -or $backupTime -lt [TimeSpan]::Zero -or $backupTime -ge [TimeSpan]::FromHours(24)) {
  throw "-BackupAt '$BackupAt' is not a time of day such as 04:00."
}
if ($PSBoundParameters.ContainsKey('TailnetHost') -and ($TailnetHost -notmatch '^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$')) {
  throw "-TailnetHost must be a plain host name (no '*', spaces or ';')."
}

function Get-CleanPath([string]$p) {
  $full = [System.IO.Path]::GetFullPath($p)
  if ($full -ne [System.IO.Path]::GetPathRoot($full)) { $full = $full.TrimEnd('\', '/') }
  $full
}
$AppDir = Get-CleanPath $AppDir
$BackupDir = Get-CleanPath $BackupDir
$workerExe = Join-Path $AppDir 'worker\jobradar.exe'
$apiExe = Join-Path $AppDir 'api\JobRadar.Api.exe'
$logDir = Get-CleanPath $LogDir
$helperDir = Join-Path $AppDir 'scripts'
$helper = Join-Path $helperDir 'backup-and-prune.ps1'
$morningHelper = Join-Path $helperDir 'morning-run.ps1'
$userId = if ($env:USERDOMAIN) { "$env:USERDOMAIN\$env:USERNAME" } else { $env:USERNAME }

function ConvertTo-SingleQuoted([string]$s) { "'" + $s.Replace("'", "''") + "'" }

# Sleep on AC stops the nightly run: warn, do not fail.
$ac = [regex]::Match((Get-JrStandbyIdleText), 'AC[^:\r\n]*:\s*0x([0-9a-fA-F]+)')
if ($ac.Success -and [Convert]::ToInt64($ac.Groups[1].Value, 16) -ne 0) {
  Write-Warning 'The PC is set to sleep on AC power, which will skip the nightly run. Set it to never: powercfg /change standby-timeout-ac 0'
}

# Every task runs hidden: conhost --headless runs the rest of its command line with no window.
$conhost = Get-JrConhostPath
if (-not $conhost) {
  Write-Warning 'conhost.exe was not found, so the tasks will open a console window. Do not close the JobRadar Web window.'
}
function New-JrAction([string]$Execute, [string]$Argument, [string]$WorkingDirectory) {
  if ($conhost) {
    $line = if ($Execute.Contains(' ')) { '"' + $Execute + '"' } else { $Execute }
    if ($Argument) { $line += ' ' + $Argument }
    New-ScheduledTaskAction -Execute $conhost -Argument ('--headless ' + $line) -WorkingDirectory $WorkingDirectory
  }
  elseif ($Argument) {
    New-ScheduledTaskAction -Execute $Execute -Argument $Argument -WorkingDirectory $WorkingDirectory
  }
  else {
    New-ScheduledTaskAction -Execute $Execute -WorkingDirectory $WorkingDirectory
  }
}

$principal = New-ScheduledTaskPrincipal -UserId $userId -LogonType Interactive -RunLevel Limited

# Nightly: output appended to a log named for the day of each run.
$nightlyCmd = "`$d = " + (ConvertTo-SingleQuoted $logDir) + '; ' +
  'New-Item -ItemType Directory -Force $d | Out-Null; ' +
  "`$f = Join-Path `$d ('nightly-' + (Get-Date -Format 'yyyy-MM-dd') + '.log'); " +
  '& ' + (ConvertTo-SingleQuoted $workerExe) + ' run --trigger schedule 2>&1 | Out-File -FilePath $f -Append -Encoding utf8; ' +
  'exit $LASTEXITCODE'
$nightlyAction = New-JrAction -Execute 'powershell.exe' -WorkingDirectory (Join-Path $AppDir 'worker') `
  -Argument ('-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' + $nightlyCmd.Replace('"', '\"') + '"')
$nightlyTrigger = New-ScheduledTaskTrigger -Daily -At ([datetime]::Today.Add($time))
$nightlySettings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
  -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew

# Morning: daily at -MorningAt. The helper tries again every 15 minutes until -MorningUntil while the run does not import
# the day's snapshot, and writes morning-<date>.log. The time limit covers the checks plus an hour for the import.
$morningCmd = '& ' + (ConvertTo-SingleQuoted $morningHelper) + ' -WorkerExe ' + (ConvertTo-SingleQuoted $workerExe) +
  ' -LogDir ' + (ConvertTo-SingleQuoted $logDir) + ' -StopAt ' + (ConvertTo-SingleQuoted $morningStop.ToString('hh\:mm')) +
  '; exit $LASTEXITCODE'
$morningAction = New-JrAction -Execute 'powershell.exe' -WorkingDirectory (Join-Path $AppDir 'worker') -Argument (
  '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' + $morningCmd.Replace('"', '\"') + '"')
$morningTrigger = New-ScheduledTaskTrigger -Daily -At ([datetime]::Today.Add($morningTime))
$morningSettings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
  -ExecutionTimeLimit ($morningStop - $morningTime + [TimeSpan]::FromHours(1)) -MultipleInstances IgnoreNew

# Backup: daily at -BackupAt, output appended to a log named for the day like the nightly's.
# A failure is written to the log too (the task's Last Run Result under conhost says nothing).
# Single-quoted paths inside -Command: a trailing backslash can never escape a quote.
$backupCmd = "`$d = " + (ConvertTo-SingleQuoted $logDir) + '; ' +
  'New-Item -ItemType Directory -Force $d | Out-Null; ' +
  "`$f = Join-Path `$d ('backup-' + (Get-Date -Format 'yyyy-MM-dd') + '.log'); " +
  '$ok = $true; try { & ' + (ConvertTo-SingleQuoted $helper) + ' -WorkerExe ' + (ConvertTo-SingleQuoted $workerExe) +
  ' -BackupDir ' + (ConvertTo-SingleQuoted $BackupDir) + ' -LogDir ' + (ConvertTo-SingleQuoted $logDir) +
  ' *>&1 | Out-File -FilePath $f -Append -Encoding utf8 } ' +
  "catch { `$ok = `$false; ('Backup failed: ' + `$_) | Out-File -FilePath `$f -Append -Encoding utf8 }; " +
  'exit [int](-not $ok)'
$backupAction = New-JrAction -Execute 'powershell.exe' -WorkingDirectory $AppDir -Argument (
  '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' + $backupCmd.Replace('"', '\"') + '"')
$backupTrigger = New-ScheduledTaskTrigger -Daily -At ([datetime]::Today.Add($backupTime))
$backupSettings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
  -ExecutionTimeLimit ([TimeSpan]::FromHours(2)) -MultipleInstances IgnoreNew

# Web: at logon, and again every minute. Under conhost a killed or crashed app exits 0, which restart-on-failure never
# sees, so the minute trigger is what brings it back; while the app runs, IgnoreNew skips the trigger.
# The exe path is always quoted under conhost (it may hold spaces); it ends in .exe, so no backslash meets the quote.
$webAction = if ($conhost) {
  New-ScheduledTaskAction -Execute $conhost -Argument ('--headless "' + $apiExe + '"') -WorkingDirectory (Join-Path $AppDir 'api')
}
else {
  New-JrAction -Execute $apiExe -WorkingDirectory (Join-Path $AppDir 'api')
}
$webTrigger = @(
  (New-ScheduledTaskTrigger -AtLogOn -User $userId),
  (New-ScheduledTaskTrigger -Once -At ([datetime]::Today) -RepetitionInterval ([TimeSpan]::FromMinutes(1)))
)
$webSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
  -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -RestartCount 3 -RestartInterval ([TimeSpan]::FromMinutes(1))

if ($PSCmdlet.ShouldProcess($logDir, 'Create log folder')) {
  New-Item -ItemType Directory -Force $logDir | Out-Null
}
if ($PSCmdlet.ShouldProcess($helperDir, 'Copy the backup and morning helper scripts')) {
  $src = Join-Path $PSScriptRoot 'backup-and-prune.ps1'
  New-Item -ItemType Directory -Force $helperDir | Out-Null
  Copy-Item -LiteralPath $src -Destination $helper -Force
  Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'morning-run.ps1') -Destination $morningHelper -Force
}

if ($TailnetHost) {
  $settingsFile = Join-Path $AppDir 'api\appsettings.json'
  if ($PSCmdlet.ShouldProcess($settingsFile, "Add '$TailnetHost' to AllowedHosts")) {
    $json = Get-Content -LiteralPath $settingsFile -Raw | ConvertFrom-Json
    $hosts = @(([string]$json.AllowedHosts) -split ';' | Where-Object { $_ })
    if ($hosts -notcontains $TailnetHost) {
      $json.AllowedHosts = (($hosts + $TailnetHost) -join ';')
      [System.IO.File]::WriteAllText($settingsFile, ($json | ConvertTo-Json -Depth 10), (New-Object System.Text.UTF8Encoding($false)))
    }
  }
}

$defs = @(
  @{ Name = 'JobRadar Nightly'; Action = $nightlyAction; Trigger = $nightlyTrigger; Settings = $nightlySettings; Desc = 'Job Radar nightly ingest' },
  @{ Name = 'JobRadar Morning'; Action = $morningAction; Trigger = $morningTrigger; Settings = $morningSettings; Desc = 'Job Radar morning ingest, checked every 15 minutes until the snapshot is imported' },
  @{ Name = 'JobRadar Backup'; Action = $backupAction; Trigger = $backupTrigger; Settings = $backupSettings; Desc = 'Job Radar daily backup, keep 14' },
  @{ Name = 'JobRadar Web'; Action = $webAction; Trigger = $webTrigger; Settings = $webSettings; Desc = 'Job Radar web app' }
)
foreach ($d in $defs) {
  if ($PSCmdlet.ShouldProcess($d.Name, 'Register scheduled task')) {
    Register-JrTask -Name $d.Name -Action $d.Action -Trigger $d.Trigger -Settings $d.Settings -Principal $principal -Description $d.Desc
  }
}

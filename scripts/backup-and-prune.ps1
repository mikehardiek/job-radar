<#
Runs `jobradar backup export` into <BackupDir>\<yyyy-MM-dd>, then prunes the folders under BackupDir
whose names are real, non-future dates (yyyy-MM-dd). Before exporting it writes the marker file
.jobradar-backup into today's folder, so a backup it started can be told from any other folder.
A folder with a manifest.json is a complete backup; all but the newest Keep (default 14) complete
backups are deleted. A folder with the marker and no manifest is a backup that did not finish: it
never counts toward Keep, and it is deleted unless it is today's. Any other folder is never touched,
nor are names that are not dates, impossible dates, future dates and reparse points (junctions,
symlinks). When today's backup already exists the export is skipped (the exporter refuses an
existing backup) and the prune still runs. Nothing is pruned when the export fails.
With -LogDir, task logs there (nightly-*.log, morning-*.log, backup-*.log, run-now-*.log) older than 30 days are
deleted first; no other file is touched, and a failure there only warns.
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)][string]$WorkerExe,
  [Parameter(Mandatory)][string]$BackupDir,
  [ValidateRange(1, 365)][int]$Keep = 14,
  [string]$LogDir
)
$ErrorActionPreference = 'Stop'

New-Item -ItemType Directory -Force $BackupDir | Out-Null
$today = Get-Date
$name = $today.ToString('yyyy-MM-dd')
$marker = '.jobradar-backup'

if ($LogDir -and (Test-Path -LiteralPath $LogDir -PathType Container)) {
  try {
    $cutoff = $today.AddDays(-30)
    Get-ChildItem -LiteralPath $LogDir -File |
      Where-Object { $_.Name -like 'nightly-*.log' -or $_.Name -like 'morning-*.log' -or $_.Name -like 'backup-*.log' -or $_.Name -like 'run-now-*.log' } |
      Where-Object { $_.LastWriteTime -lt $cutoff } |
      Remove-Item -Force
  }
  catch {
    Write-Warning "Old logs were not all deleted: $($_.Exception.Message)"
  }
}

if (-not (Test-Path -LiteralPath (Join-Path $BackupDir "$name\manifest.json"))) {
  # The marker goes first: a folder this script started is a backup even if the export dies halfway.
  $todayDir = Join-Path $BackupDir $name
  New-Item -ItemType Directory -Force $todayDir | Out-Null
  Set-Content -LiteralPath (Join-Path $todayDir $marker) -Value 'Written by backup-and-prune.ps1 before the export.' -Encoding ASCII
  # When the task sends this script's output to a log, Windows PowerShell turns each stderr line of a native
  # command into an error record, which 'Stop' would make fatal; the exit code decides instead.
  $ErrorActionPreference = 'Continue'
  & $WorkerExe backup export --to $BackupDir --name $name 2>&1 | ForEach-Object { "$_" }
  $code = $LASTEXITCODE
  $ErrorActionPreference = 'Stop'
  if ($code -ne 0) { throw "backup export failed with exit code $code" }
}

$dated = foreach ($d in Get-ChildItem -LiteralPath $BackupDir -Directory) {
  if ($d.Attributes -band [System.IO.FileAttributes]::ReparsePoint) { continue }
  $when = [datetime]::MinValue
  if (-not [datetime]::TryParseExact($d.Name, 'yyyy-MM-dd', [System.Globalization.CultureInfo]::InvariantCulture,
      [System.Globalization.DateTimeStyles]::None, [ref]$when)) { continue }
  if ($when.Date -gt $today.Date) { continue }
  $d
}
function Test-Complete($dir) { Test-Path -LiteralPath (Join-Path $dir.FullName 'manifest.json') -PathType Leaf }
$complete = @($dated | Where-Object { Test-Complete $_ })
$partial = @($dated | Where-Object {
    $_.Name -ne $name -and -not (Test-Complete $_) -and (Test-Path -LiteralPath (Join-Path $_.FullName $marker) -PathType Leaf)
  })
foreach ($old in ($complete | Sort-Object Name -Descending | Select-Object -Skip $Keep)) {
  Remove-Item -LiteralPath $old.FullName -Recurse -Force
}
foreach ($old in $partial) {
  Remove-Item -LiteralPath $old.FullName -Recurse -Force
}

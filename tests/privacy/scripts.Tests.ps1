# Tests for scripts/install-tasks.ps1, scripts/backup-and-prune.ps1 and scripts/publish.ps1.
# The scheduled-task cmdlets, powercfg, dotnet and npm are all mocked, and every file write
# goes under TestDrive:. No real task is ever registered.

BeforeAll {
  $script:Root = [string](Resolve-Path (Join-Path $PSScriptRoot '..\..'))
  $script:Install = Join-Path $script:Root 'scripts\install-tasks.ps1'
  $script:Backup = Join-Path $script:Root 'scripts\backup-and-prune.ps1'
  $script:Publish = Join-Path $script:Root 'scripts\publish.ps1'

  # Stubs for the wrapper functions the scripts define only when absent, so Mock has something to replace.
  function Get-JrStandbyIdleText { '' }
  function Get-JrConhostPath { }
  function Get-JrRunningAppProcess { param($AppDir) }
  function Register-JrTask { param($Name, $Action, $Trigger, $Settings, $Principal, $Description) }
  function Invoke-JrDotnetPublish { param($Project, $Output, $Configuration) }
  function Invoke-JrNpm { param($WebDir, [string[]]$NpmArgs) }
  function Stop-JrMcpProcess { param($AppDir) }
  function Invoke-JrMcpbPack { param($StagingDir, $Output, $WebDir) }

  # A fake repo for publish.ps1: a built web/dist and the real MCP manifest template and README.
  function New-JrPublishRepo([string]$Repo) {
    New-Item -ItemType Directory -Force (Join-Path $Repo 'web\dist\assets') | Out-Null
    Set-Content (Join-Path $Repo 'web\dist\index.html') '<html></html>'
    Set-Content (Join-Path $Repo 'web\dist\assets\app.js') '//'
    $mcpb = Join-Path $Repo 'src\JobRadar.Mcp\mcpb'
    New-Item -ItemType Directory -Force $mcpb | Out-Null
    Copy-Item (Join-Path $script:Root 'src\JobRadar.Mcp\mcpb\manifest.template.json') $mcpb
    Copy-Item (Join-Path $script:Root 'src\JobRadar.Mcp\mcpb\README.md') $mcpb
  }

  # A dated backup folder; -Complete adds the manifest that marks a finished export, -Partial the marker the backup
  # helper writes before exporting (a started backup that did not finish).
  function New-JrBackupFolder([string]$Root, [string]$Name, [switch]$Complete, [switch]$Partial) {
    $dir = Join-Path $Root $Name
    New-Item -ItemType Directory -Force $dir | Out-Null
    if ($Complete) { Set-Content (Join-Path $dir 'manifest.json') '{}' }
    if ($Partial) { Set-Content (Join-Path $dir '.jobradar-backup') '' }
  }

  # A fake worker that makes the backup folder it is asked for and, like the real exporter, writes the manifest last.
  function New-JrFakeWorker([string]$Path) {
    Set-Content $Path "@echo off`r`nmkdir `"%~4\%~6`"`r`necho {}> `"%~4\%~6\manifest.json`"`r`nexit /b 0" -Encoding ASCII
  }

  # The -Command text of a registered powershell.exe task, as powershell.exe receives it.
  function Get-JrTaskCommand($Task) {
    $arg = [string]$Task.Action.Argument
    $at = $arg.IndexOf('-Command "')
    $arg.Substring($at + 10, $arg.Length - $at - 11).Replace('\"', '"')
  }
}

Describe 'install-tasks.ps1' {
  BeforeEach {
    $global:JrReg = @{}
    $global:JrUnreg = [System.Collections.Generic.List[string]]::new()
    Mock New-ScheduledTaskAction {
      [pscustomobject]@{ Execute = $Execute; Argument = $Argument; WorkingDirectory = $WorkingDirectory }
    }
    Mock New-ScheduledTaskTrigger {
      [pscustomobject]@{ Daily = [bool]$Daily; Once = [bool]$Once; AtLogOn = [bool]$AtLogOn; At = $At; User = $User
        Repetition = [pscustomobject]@{ Interval = $RepetitionInterval; Duration = $RepetitionDuration } }
    }
    Mock New-ScheduledTaskSettingsSet {
      [pscustomobject]@{ StartWhenAvailable = [bool]$StartWhenAvailable; AllowStartIfOnBatteries = [bool]$AllowStartIfOnBatteries
        DontStopIfGoingOnBatteries = [bool]$DontStopIfGoingOnBatteries; ExecutionTimeLimit = $ExecutionTimeLimit
        MultipleInstances = $MultipleInstances; RestartCount = $RestartCount; RestartInterval = $RestartInterval }
    }
    Mock New-ScheduledTaskPrincipal { [pscustomobject]@{ UserId = $UserId; LogonType = $LogonType; RunLevel = $RunLevel } }
    Mock Register-ScheduledTask { throw 'the real cmdlet must never run in tests' }
    Mock Register-JrTask { $global:JrReg[$Name] = [pscustomobject]@{ Action = $Action; Trigger = $Trigger; Settings = $Settings; Principal = $Principal } }
    Mock Unregister-ScheduledTask { $global:JrUnreg.Add($TaskName) }
    Mock Get-JrRunningAppProcess { @() }
    Mock Get-JrStandbyIdleText { "    Current AC Power Setting Index: 0x00000000`n    Current DC Power Setting Index: 0x00000258" }
    Mock Get-JrConhostPath { 'C:\Windows\System32\conhost.exe' }
    $script:App = Join-Path $TestDrive 'app'
    $script:Bak = Join-Path $TestDrive 'backups'
    $script:Logs = Join-Path $TestDrive 'logs'
    New-Item -ItemType Directory -Force (Join-Path $script:App 'api') | Out-Null
    Set-Content (Join-Path $script:App 'api\appsettings.json') '{"AllowedHosts":"localhost;127.0.0.1;[::1]"}'
  }

  It 'Registers_four_tasks_for_current_user' {
    & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs
    $global:JrReg.Keys | Sort-Object | Should -Be @('JobRadar Backup', 'JobRadar Morning', 'JobRadar Nightly', 'JobRadar Web')
    foreach ($t in $global:JrReg.Values) {
      $t.Principal.UserId | Should -Match ([regex]::Escape($env:USERNAME))
      "$($t.Principal.LogonType)" | Should -Be 'Interactive'
    }
  }

  It 'Nightly_runs_once_at_0200_by_default' {
    & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs
    $n = $global:JrReg['JobRadar Nightly']
    $n.Trigger.Daily | Should -BeTrue
    $n.Trigger.At.TimeOfDay | Should -Be ([TimeSpan]::Parse('02:00'))
    $n.Trigger.Repetition.Interval | Should -BeNullOrEmpty
  }

  It 'Nightly_time_can_be_set_with_catch_up_and_no_time_limit' {
    & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs -NightlyAt 03:15
    $n = $global:JrReg['JobRadar Nightly']
    $n.Trigger.At.TimeOfDay | Should -Be ([TimeSpan]::Parse('03:15'))
    $n.Trigger.Repetition.Interval | Should -BeNullOrEmpty
    $n.Settings.StartWhenAvailable | Should -BeTrue
    $n.Settings.AllowStartIfOnBatteries | Should -BeTrue
    $n.Settings.DontStopIfGoingOnBatteries | Should -BeTrue
    $n.Settings.ExecutionTimeLimit | Should -Be ([TimeSpan]::Zero)
    "$($n.Settings.MultipleInstances)" | Should -Be 'IgnoreNew'
  }

  It 'Nightly_runs_with_trigger_schedule' {
    & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs
    $n = $global:JrReg['JobRadar Nightly']
    $n.Action.Argument | Should -Match ([regex]::Escape('worker\jobradar.exe'))
    $n.Action.Argument | Should -Match 'run --trigger schedule'
    $n.Action.Argument | Should -Match 'nightly-'
    $n.Action.Argument | Should -Match 'Get-Date'   # the date is computed per run, not at install
  }

  It 'Morning_runs_daily_at_1000_by_default_through_the_helper' {
    & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs
    $m = $global:JrReg['JobRadar Morning']
    $m.Trigger.Daily | Should -BeTrue
    $m.Trigger.At.TimeOfDay | Should -Be ([TimeSpan]::Parse('10:00'))
    $m.Trigger.Repetition.Interval | Should -BeNullOrEmpty
    $m.Settings.StartWhenAvailable | Should -BeTrue
    $m.Settings.ExecutionTimeLimit | Should -Be ([TimeSpan]::FromHours(5))
    "$($m.Settings.MultipleInstances)" | Should -Be 'IgnoreNew'
    $m.Action.Execute | Should -Be 'C:\Windows\System32\conhost.exe'
    $cmd = Get-JrTaskCommand $m
    $cmd | Should -Match ([regex]::Escape("& '" + (Join-Path $script:App 'scripts\morning-run.ps1') + "'"))
    $cmd | Should -Match ([regex]::Escape("-WorkerExe '" + (Join-Path $script:App 'worker\jobradar.exe') + "'"))
    $cmd | Should -Match ([regex]::Escape("-LogDir '" + $script:Logs + "'"))
    $cmd | Should -Match ([regex]::Escape("-StopAt '14:00'"))
    Test-Path (Join-Path $script:App 'scripts\morning-run.ps1') | Should -BeTrue
  }

  It 'Morning_time_can_be_set_and_must_be_a_time_of_day' {
    & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs -MorningAt 10:15
    $global:JrReg['JobRadar Morning'].Trigger.At.TimeOfDay | Should -Be ([TimeSpan]::Parse('10:15'))
    { & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs -MorningAt 25:00 } | Should -Throw '*MorningAt*'
  }

  It 'Morning_last_check_time_can_be_set_and_must_be_after_the_start' {
    & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs -MorningUntil 13:30
    Get-JrTaskCommand $global:JrReg['JobRadar Morning'] | Should -Match ([regex]::Escape("-StopAt '13:30'"))
    { & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs -MorningUntil 09:00 } | Should -Throw '*MorningUntil*'
    { & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs -MorningUntil 'noon' } | Should -Throw '*MorningUntil*'
  }

  Context 'morning-run.ps1' {
  BeforeAll {
    $script:Morning = Join-Path $script:Root 'scripts\morning-run.ps1'
    # A fake worker that answers each call with the next line of $Answers ("<exit code>|<output line>") and
    # appends its arguments to calls.txt beside it.
    function New-JrSequenceWorker([string]$Dir, [string[]]$Answers) {
      New-Item -ItemType Directory -Force $Dir | Out-Null
      $lines = @('@echo off', 'echo %*>> "%~dp0calls.txt"', 'set n=0', 'for /f %%c in (''type "%~dp0calls.txt" ^| "%SystemRoot%\System32\find.exe" /c /v ""'') do set n=%%c')
      for ($i = 0; $i -lt $Answers.Count; $i++) {
        $code, $text = $Answers[$i] -split '\|', 2
        $lines += "if %n%==$($i + 1) (echo $($text.Replace('(', '^(').Replace(')', '^)'))& exit /b $code)"
      }
      $lines += 'exit /b 99'
      $path = Join-Path $Dir 'jobradar.cmd'
      Set-Content $path ($lines -join "`r`n") -Encoding ASCII
      $path
    }
    function Get-JrCalls([string]$Dir) { @(Get-Content (Join-Path $Dir 'calls.txt') | ForEach-Object { $_.Trim() }) }
  }

  It 'Morning_a_run_that_imports_runs_once' {
    $dir = Join-Path $TestDrive 'm1'
    $w = New-JrSequenceWorker $dir @('0|run succeeded (run 7)')
    $logs = Join-Path $dir 'logs'
    & $script:Morning -WorkerExe $w -LogDir $logs -RetryWaitSeconds 0 -StopAt '23:59:59'
    $LASTEXITCODE | Should -Be 0
    Get-JrCalls $dir | Should -Be @('run --trigger schedule')
    $log = Join-Path $logs ('morning-' + (Get-Date -Format 'yyyy-MM-dd') + '.log')
    Get-Content $log -Raw | Should -Match 'run succeeded \(run 7\)'
  }

  It 'Morning_keeps_checking_until_the_snapshot_is_out' {
    $dir = Join-Path $TestDrive 'm2'
    $w = New-JrSequenceWorker $dir @('0|run no_new_snapshot', '0|run already_processed: Snapshot already processed.', '2|run failed (run 10): boom', '0|run succeeded (run 8)')
    $logs = Join-Path $dir 'logs'
    & $script:Morning -WorkerExe $w -LogDir $logs -RetryWaitSeconds 0 -StopAt '23:59:59'
    $LASTEXITCODE | Should -Be 0
    (Get-JrCalls $dir).Count | Should -Be 4
    $text = Get-Content (Join-Path $logs ('morning-' + (Get-Date -Format 'yyyy-MM-dd') + '.log')) -Raw
    $text | Should -Match 'run no_new_snapshot'
    $text | Should -Match 'Try 4\.'
    $text | Should -Match 'run succeeded \(run 8\)'
  }

  It 'Morning_tries_once_and_gives_up_when_the_next_check_is_after_the_stop_time' {
    $dir = Join-Path $TestDrive 'm4'
    $w = New-JrSequenceWorker $dir @('0|run no_new_snapshot', '0|run succeeded (run 12)')
    $logs = Join-Path $dir 'logs'
    & $script:Morning -WorkerExe $w -LogDir $logs -RetryWaitSeconds 1 -StopAt '00:00'
    $LASTEXITCODE | Should -Be 1
    (Get-JrCalls $dir).Count | Should -Be 1
    Get-Content (Join-Path $logs ('morning-' + (Get-Date -Format 'yyyy-MM-dd') + '.log')) -Raw | Should -Match 'Giving up'
  }

  It 'Morning_waits_for_the_next_check_time_on_the_clock' {
    $dir = Join-Path $TestDrive 'm5'
    $w = New-JrSequenceWorker $dir @('2|run failed (run 13): boom', '0|run succeeded (run 14)')
    $logs = Join-Path $dir 'logs'
    & $script:Morning -WorkerExe $w -LogDir $logs -RetryWaitSeconds 2 -StopAt '23:59:59'
    $LASTEXITCODE | Should -Be 0
    $text = Get-Content (Join-Path $logs ('morning-' + (Get-Date -Format 'yyyy-MM-dd') + '.log')) -Raw
    $m = [regex]::Match($text, 'Next try at \d\d:\d\d:(\d\d)')
    $m.Success | Should -BeTrue
    [int]$m.Groups[1].Value % 2 | Should -Be 0
  }

  It 'Morning_slots_fall_on_the_quarter_hours' {
    . $script:Morning -WorkerExe 'unused' -LogDir (Join-Path $TestDrive 'm6')
    Get-JrNextSlot ([datetime]'2026-12-14T10:00:07') 900 | Should -Be ([datetime]'2026-12-14T10:15:00')
    Get-JrNextSlot ([datetime]'2026-12-14T13:45:00') 900 | Should -Be ([datetime]'2026-12-14T14:00:00')
    Get-JrNextSlot ([datetime]'2026-12-14T10:07:30') 900 | Should -Be ([datetime]'2026-12-14T10:15:00')
    Get-JrNextSlot ([datetime]'2026-12-14T10:07:30') 0 | Should -Be ([datetime]'2026-12-14T10:07:30')
  }
  }

  It 'Backup_time_can_be_set_and_must_be_a_time_of_day' {
    & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs -BackupAt 05:45
    $global:JrReg['JobRadar Backup'].Trigger.At.TimeOfDay | Should -Be ([TimeSpan]::Parse('05:45'))
    { & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs -BackupAt 'noon' } |
      Should -Throw '*-BackupAt*'
  }

  It 'Backup_keeps_newest_fourteen' {
    & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs -NightlyAt 03:15
    $t = $global:JrReg['JobRadar Backup']
    $t.Trigger.At.TimeOfDay | Should -Be ([TimeSpan]::Parse('04:00'))   # its own time, not tied to the nightly start
    $t.Action.Argument | Should -Match 'backup-and-prune.ps1'

    # The helper script itself, with a fake worker that makes the folder it is asked for.
    $root = Join-Path $TestDrive 'bk'
    New-Item -ItemType Directory -Force $root | Out-Null
    $fake = Join-Path $TestDrive 'fake-jobradar.cmd'
    New-JrFakeWorker $fake
    1..16 | ForEach-Object { New-JrBackupFolder $root ([datetime]'2020-01-01').AddDays($_).ToString('yyyy-MM-dd') -Complete }
    New-Item -ItemType Directory (Join-Path $root 'notes') | Out-Null
    New-Item -ItemType Directory (Join-Path $root '2020-1-1') | Out-Null
    Set-Content (Join-Path $root '2019-01-01.txt') 'x'
    & $script:Backup -WorkerExe $fake -BackupDir $root
    $dated = @(Get-ChildItem $root -Directory | Where-Object Name -Match '^\d{4}-\d{2}-\d{2}$' | Sort-Object Name)
    $dated.Count | Should -Be 14
    $dated[-1].Name | Should -Be (Get-Date -Format 'yyyy-MM-dd')
    $dated[0].Name | Should -Be '2020-01-05'
    Test-Path (Join-Path $root 'notes') | Should -BeTrue
    Test-Path (Join-Path $root '2020-1-1') | Should -BeTrue
    Test-Path (Join-Path $root '2019-01-01.txt') | Should -BeTrue
  }

  It 'Backup_prunes_nothing_when_export_fails' {
    $root = Join-Path $TestDrive 'bk2'
    New-Item -ItemType Directory -Force $root | Out-Null
    $fake = Join-Path $TestDrive 'bad-jobradar.cmd'
    Set-Content $fake "@echo off`r`nexit /b 3" -Encoding ASCII
    1..16 | ForEach-Object { New-Item -ItemType Directory (Join-Path $root ([datetime]'2020-01-01').AddDays($_).ToString('yyyy-MM-dd')) | Out-Null }
    { & $script:Backup -WorkerExe $fake -BackupDir $root } | Should -Throw
    $today = Get-Date -Format 'yyyy-MM-dd'
    @(Get-ChildItem $root -Directory | Where-Object Name -ne $today).Count | Should -Be 16
    # The started backup is marked, so the next run removes it as unfinished.
    @(Get-ChildItem (Join-Path $root $today) -Force -File | ForEach-Object Name) | Should -Be @('.jobradar-backup')
  }

  It 'Paths_with_trailing_backslash_and_spaces_give_a_correct_backup_argument' {
    $bk = (Join-Path $TestDrive 'my backups') + '\'
    $app = (Join-Path $TestDrive 'my app') + '\'
    New-Item -ItemType Directory -Force (Join-Path $app 'api') | Out-Null
    & $script:Install -AppDir $app -BackupDir $bk -LogDir ((Join-Path $TestDrive 'my logs') + '\')
    $arg = $global:JrReg['JobRadar Backup'].Action.Argument
    $arg | Should -Not -Match '\\"'
    $arg | Should -Match ([regex]::Escape("-BackupDir '" + (Join-Path $TestDrive 'my backups') + "'"))
    $arg | Should -Match ([regex]::Escape("'" + (Join-Path $TestDrive 'my app') + '\worker\jobradar.exe'''))
    $global:JrReg['JobRadar Nightly'].Action.Argument | Should -Not -Match '\\"'
    $global:JrReg['JobRadar Web'].Action.Argument | Should -Be ('--headless "' + (Join-Path $TestDrive 'my app') + '\api\JobRadar.Api.exe"')
  }

  It 'All_four_tasks_start_hidden_through_conhost_headless' {
    & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs
    $ps = '--headless powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "'
    foreach ($n in 'JobRadar Nightly', 'JobRadar Morning', 'JobRadar Backup', 'JobRadar Web') {
      $global:JrReg[$n].Action.Execute | Should -Be 'C:\Windows\System32\conhost.exe'
    }
    $global:JrReg['JobRadar Nightly'].Action.Argument.StartsWith($ps) | Should -BeTrue
    $global:JrReg['JobRadar Nightly'].Action.Argument | Should -Match 'run --trigger schedule'
    $global:JrReg['JobRadar Backup'].Action.Argument.StartsWith($ps) | Should -BeTrue
    $global:JrReg['JobRadar Backup'].Action.Argument | Should -Match 'backup-and-prune.ps1'
    $global:JrReg['JobRadar Web'].Action.Argument | Should -Be ('--headless "' + (Join-Path $script:App 'api\JobRadar.Api.exe') + '"')
    $global:JrReg['JobRadar Web'].Action.WorkingDirectory | Should -Be (Join-Path $script:App 'api')
  }

  It 'Without_conhost_tasks_start_directly_with_a_warning' {
    Mock Get-JrConhostPath { $null }
    $w = & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs 3>&1 | Where-Object { $_ -is [System.Management.Automation.WarningRecord] }
    ($w | Out-String) | Should -Match 'conhost'
    $global:JrReg['JobRadar Nightly'].Action.Execute | Should -Be 'powershell.exe'
    $global:JrReg['JobRadar Nightly'].Action.Argument.StartsWith('-NoProfile ') | Should -BeTrue
    $global:JrReg['JobRadar Web'].Action.Execute | Should -Be (Join-Path $script:App 'api\JobRadar.Api.exe')
  }

  It 'Backup_rerun_on_the_same_day_skips_export_and_still_prunes' {
    $root = Join-Path $TestDrive 'bk3'
    $today = Get-Date -Format 'yyyy-MM-dd'
    New-Item -ItemType Directory -Force (Join-Path $root $today) | Out-Null
    Set-Content (Join-Path $root "$today\manifest.json") '{}'
    1..16 | ForEach-Object { New-JrBackupFolder $root ([datetime]'2020-01-01').AddDays($_).ToString('yyyy-MM-dd') -Complete }
    $log = Join-Path $TestDrive 'calls.txt'
    $fake = Join-Path $TestDrive 'logging-jobradar.cmd'
    Set-Content $fake "@echo off`r`necho called>> `"$log`"`r`nexit /b 1" -Encoding ASCII
    { & $script:Backup -WorkerExe $fake -BackupDir $root } | Should -Not -Throw
    Test-Path $log | Should -BeFalse
    @(Get-ChildItem $root -Directory | Where-Object Name -Match '^\d{4}-\d{2}-\d{2}$').Count | Should -Be 14
    Test-Path (Join-Path $root "$today\manifest.json") | Should -BeTrue
  }

  It 'Backup_refuses_a_keep_count_below_one' {
    $root = Join-Path $TestDrive 'bk4'
    { & $script:Backup -WorkerExe 'x.cmd' -BackupDir $root -Keep 0 } | Should -Throw
    Test-Path $root | Should -BeFalse
  }

  It 'Backup_never_deletes_reparse_points_impossible_dates_or_future_dates' {
    $root = Join-Path $TestDrive 'bk5'
    $target = Join-Path $TestDrive 'precious'
    New-Item -ItemType Directory -Force $root, $target | Out-Null
    Set-Content (Join-Path $target 'keep.txt') 'x'
    New-Item -ItemType Junction -Path (Join-Path $root '2001-01-01') -Target $target | Out-Null
    New-Item -ItemType Directory (Join-Path $root '2020-02-30'), (Join-Path $root '2999-01-01') | Out-Null
    $fake = Join-Path $TestDrive 'fake2-jobradar.cmd'
    Set-Content $fake "@echo off`r`nmkdir `"%~4\%~6`"`r`nexit /b 0" -Encoding ASCII
    & $script:Backup -WorkerExe $fake -BackupDir $root -Keep 1
    Test-Path (Join-Path $target 'keep.txt') | Should -BeTrue
    Test-Path (Join-Path $root '2001-01-01') | Should -BeTrue
    Test-Path (Join-Path $root '2020-02-30') | Should -BeTrue
    Test-Path (Join-Path $root '2999-01-01') | Should -BeTrue
  }
  It 'Backup_counts_only_folders_with_a_manifest_and_removes_incomplete_ones' {
    $root = Join-Path $TestDrive 'bk6'
    $today = Get-Date -Format 'yyyy-MM-dd'
    1..16 | ForEach-Object { New-JrBackupFolder $root ([datetime]'2020-01-01').AddDays($_).ToString('yyyy-MM-dd') -Complete }
    # Killed exports: dated folders with no manifest, newer than every complete one.
    New-JrBackupFolder $root '2021-06-01' -Partial
    Set-Content (Join-Path $root '2021-06-01\Jobs.json') '[]'
    New-JrBackupFolder $root '2021-06-02' -Partial
    $fake = Join-Path $TestDrive 'fake6-jobradar.cmd'
    New-JrFakeWorker $fake
    & $script:Backup -WorkerExe $fake -BackupDir $root
    Test-Path (Join-Path $root '2021-06-01') | Should -BeFalse
    Test-Path (Join-Path $root '2021-06-02') | Should -BeFalse
    $kept = @(Get-ChildItem $root -Directory | Sort-Object Name)
    $kept.Count | Should -Be 14
    @($kept | Where-Object { -not (Test-Path (Join-Path $_.FullName 'manifest.json')) }).Count | Should -Be 0
    $kept[-1].Name | Should -Be $today
    $kept[0].Name | Should -Be '2020-01-05'
  }

  It 'Backup_keeps_an_incomplete_folder_of_today_and_follows_the_safety_rules' {
    $root = Join-Path $TestDrive 'bk7'
    $target = Join-Path $TestDrive 'precious7'
    New-Item -ItemType Directory -Force $root, $target | Out-Null
    Set-Content (Join-Path $target 'keep.txt') 'x'
    New-Item -ItemType Junction -Path (Join-Path $root '2001-01-01') -Target $target | Out-Null
    New-JrBackupFolder $root '2020-02-30'
    New-JrBackupFolder $root '2999-01-01'
    New-JrBackupFolder $root '2020-1-1'
    New-JrBackupFolder $root '2020-03-01' -Partial
    # A worker that exits 0 but leaves no manifest: today's folder is not removed by its own prune.
    $fake = Join-Path $TestDrive 'nomanifest-jobradar.cmd'
    Set-Content $fake "@echo off`r`nmkdir `"%~4\%~6`"`r`nexit /b 0" -Encoding ASCII
    & $script:Backup -WorkerExe $fake -BackupDir $root
    Test-Path (Join-Path $root (Get-Date -Format 'yyyy-MM-dd')) | Should -BeTrue
    Test-Path (Join-Path $root '2020-03-01') | Should -BeFalse
    Test-Path (Join-Path $target 'keep.txt') | Should -BeTrue
    Test-Path (Join-Path $root '2001-01-01') | Should -BeTrue
    Test-Path (Join-Path $root '2020-02-30') | Should -BeTrue
    Test-Path (Join-Path $root '2999-01-01') | Should -BeTrue
    Test-Path (Join-Path $root '2020-1-1') | Should -BeTrue
  }

  It 'Backup_never_touches_a_dated_folder_it_did_not_create' {
    $root = Join-Path $TestDrive 'bk8'
    # The user's own folder that happens to have a date for a name, and a started backup that never finished.
    New-Item -ItemType Directory -Force (Join-Path $root '2026-01-05') | Out-Null
    Set-Content (Join-Path $root '2026-01-05\holiday-photos.txt') 'x'
    New-JrBackupFolder $root '2021-06-01' -Partial
    1..16 | ForEach-Object { New-JrBackupFolder $root ([datetime]'2020-01-01').AddDays($_).ToString('yyyy-MM-dd') -Complete }
    $fake = Join-Path $TestDrive 'fake8-jobradar.cmd'
    New-JrFakeWorker $fake
    & $script:Backup -WorkerExe $fake -BackupDir $root
    Test-Path (Join-Path $root '2026-01-05\holiday-photos.txt') | Should -BeTrue
    Test-Path (Join-Path $root '2021-06-01') | Should -BeFalse
    # Today's backup carries the marker, written before the export.
    Test-Path (Join-Path $root ((Get-Date -Format 'yyyy-MM-dd') + '\.jobradar-backup')) | Should -BeTrue
    @(Get-ChildItem $root -Directory | Where-Object { Test-Path (Join-Path $_.FullName 'manifest.json') }).Count | Should -Be 14
  }

  It 'Backup_deletes_task_logs_older_than_30_days_and_nothing_else' {
    $root = Join-Path $TestDrive 'bk9'
    $logs = Join-Path $TestDrive 'logs9'
    New-Item -ItemType Directory -Force $logs | Out-Null
    $old = (Get-Date).AddDays(-31)
    $recent = (Get-Date).AddDays(-29)
    foreach ($name in 'nightly-2020-01-01.log', 'morning-2020-01-01.log', 'backup-2020-01-01.log', 'run-now-20200101-020000.log', 'notes.log', 'nightly-2020-01-01.txt', 'keep-backup-2020.log') {
      $f = Join-Path $logs $name
      Set-Content $f 'x'
      (Get-Item $f).LastWriteTime = $old
    }
    foreach ($name in 'nightly-2026-01-01.log', 'morning-2026-01-01.log', 'backup-2026-01-01.log', 'run-now-20260101-020000.log') {
      $f = Join-Path $logs $name
      Set-Content $f 'x'
      (Get-Item $f).LastWriteTime = $recent
    }
    $fake = Join-Path $TestDrive 'fake9-jobradar.cmd'
    New-JrFakeWorker $fake
    & $script:Backup -WorkerExe $fake -BackupDir $root -LogDir $logs
    $left = @(Get-ChildItem $logs -File | ForEach-Object Name | Sort-Object)
    $left | Should -Be @('backup-2026-01-01.log', 'keep-backup-2020.log', 'morning-2026-01-01.log', 'nightly-2020-01-01.txt', 'nightly-2026-01-01.log', 'notes.log', 'run-now-20260101-020000.log')
  }

  It 'Backup_task_passes_the_log_folder_to_the_helper' {
    & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs
    $cmd = Get-JrTaskCommand $global:JrReg['JobRadar Backup']
    $cmd | Should -Match ([regex]::Escape("-LogDir '" + $script:Logs + "'"))
  }

  It 'Backup_task_writes_its_output_to_a_dated_log_in_the_log_folder' {
    & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs
    $cmd = Get-JrTaskCommand $global:JrReg['JobRadar Backup']
    $cmd | Should -Match 'backup-'
    $cmd | Should -Match 'Get-Date'   # the date is computed per run, not at install
    $cmd | Should -Match ([regex]::Escape("'" + $script:Logs + "'"))

    # Run the task's command as the scheduler would, with a fake worker in place of jobradar.exe.
    $worker = "'" + (Join-Path $script:App 'worker\jobradar.exe') + "'"
    $cmd | Should -Match ([regex]::Escape($worker))
    $log = Join-Path $script:Logs ('backup-' + (Get-Date -Format 'yyyy-MM-dd') + '.log')
    $bad = Join-Path $TestDrive 'failing-jobradar.cmd'
    Set-Content $bad "@echo off`r`necho exporting tables`r`necho the backup drive is missing 1>&2`r`nexit /b 3" -Encoding ASCII
    powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command ($cmd.Replace($worker, "'$bad'"))
    $LASTEXITCODE | Should -Be 1
    $text = Get-Content -LiteralPath $log -Raw
    $text | Should -Match 'exporting tables'
    $text | Should -Match 'the backup drive is missing'
    $text | Should -Match 'exit code 3'

    # A worker that writes to stderr and succeeds still succeeds, and its output is appended.
    $good = Join-Path $TestDrive 'noisy-jobradar.cmd'
    Set-Content $good "@echo off`r`necho a warning on stderr 1>&2`r`nmkdir `"%~4\%~6`"`r`necho {}> `"%~4\%~6\manifest.json`"`r`nexit /b 0" -Encoding ASCII
    powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command ($cmd.Replace($worker, "'$good'"))
    $LASTEXITCODE | Should -Be 0
    $text = Get-Content -LiteralPath $log -Raw
    $text | Should -Match 'exit code 3'
    $text | Should -Match 'a warning on stderr'
    Test-Path (Join-Path $script:Bak ((Get-Date -Format 'yyyy-MM-dd') + '\manifest.json')) | Should -BeTrue
  }

  It 'Web_task_comes_back_within_a_minute_after_the_app_exits' {
    & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs
    $w = $global:JrReg['JobRadar Web']
    $w.Action.Argument | Should -Match ([regex]::Escape('api\JobRadar.Api.exe'))
    # At logon, and every minute after: a killed app exits 0 under conhost, which no restart-on-failure setting sees,
    # so the minute trigger starts it again; while it runs, IgnoreNew skips the trigger.
    $triggers = @($w.Trigger)
    $triggers.Count | Should -Be 2
    @($triggers | Where-Object AtLogOn).Count | Should -Be 1
    $every = @($triggers | Where-Object Once)
    $every.Count | Should -Be 1
    $every[0].Repetition.Interval | Should -Be ([TimeSpan]::FromMinutes(1))
    $every[0].Repetition.Duration | Should -BeNullOrEmpty
    $w.Settings.MultipleInstances | Should -Be 'IgnoreNew'
    $w.Settings.RestartCount | Should -Be 3
    $w.Settings.RestartInterval | Should -Be ([TimeSpan]::FromMinutes(1))
    $w.Settings.ExecutionTimeLimit | Should -Be ([TimeSpan]::Zero)
  }

  It 'Warns_when_sleep_enabled_on_ac' {
    Mock Get-JrStandbyIdleText { "    Current AC Power Setting Index: 0x00000708`n    Current DC Power Setting Index: 0x00000258" }
    $w = & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs 3>&1 | Where-Object { $_ -is [System.Management.Automation.WarningRecord] }
    ($w | Out-String) | Should -Match 'sleep'
    $global:JrReg.Count | Should -Be 4
  }

  It 'No_warning_when_sleep_is_off_on_ac' {
    $w = & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs 3>&1 | Where-Object { $_ -is [System.Management.Automation.WarningRecord] }
    $w | Should -BeNullOrEmpty
  }

  It 'Uninstall_removes_all_four' {
    & $script:Install -Uninstall
    $global:JrUnreg | Sort-Object | Should -Be @('JobRadar Backup', 'JobRadar Morning', 'JobRadar Nightly', 'JobRadar Web')
    Should -Invoke Register-JrTask -Times 0
  }

  It 'WhatIf_registers_nothing' {
    & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs -WhatIf
    Should -Invoke Register-JrTask -Times 0
  }

  It 'Requires_BackupDir_unless_uninstall' {
    { & $script:Install -AppDir $script:App } | Should -Throw
  }

  It 'TailnetHost_is_appended_to_AllowedHosts' {
    & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs -TailnetHost 'box.example.ts.net'
    $j = Get-Content (Join-Path $script:App 'api\appsettings.json') -Raw | ConvertFrom-Json
    $j.AllowedHosts | Should -Be 'localhost;127.0.0.1;[::1];box.example.ts.net'
  }

  It 'TailnetHost_with_wildcard_space_or_semicolon_is_refused' {
    foreach ($bad in '*', 'a b', 'a;b', '*.ts.net') {
      { & $script:Install -AppDir $script:App -BackupDir $script:Bak -LogDir $script:Logs -TailnetHost $bad } | Should -Throw
    }
    $global:JrReg.Count | Should -Be 0
  }
}

Describe 'publish.ps1' {
  BeforeEach {
    $script:Repo = Join-Path $TestDrive 'repo'
    $script:Out = Join-Path $TestDrive 'out'
    Remove-Item $script:Repo, $script:Out -Recurse -Force -ErrorAction SilentlyContinue
    New-JrPublishRepo $script:Repo
    $global:JrNpm = [System.Collections.Generic.List[string]]::new()
    $global:JrSteps = [System.Collections.Generic.List[string]]::new()
    Mock Get-JrRunningAppProcess { @() }
    Mock Invoke-JrNpm { $global:JrNpm.Add(($NpmArgs -join ' ')) }
    Mock Stop-JrMcpProcess { $global:JrSteps.Add('stop'); 0 }
    Mock Invoke-JrMcpbPack {
      $global:JrSteps.Add('pack')
      Copy-Item (Join-Path $StagingDir 'manifest.json') $Output
    }
    Mock Invoke-JrDotnetPublish {
      $global:JrSteps.Add('publish ' + [System.IO.Path]::GetFileNameWithoutExtension($Project))
      New-Item -ItemType Directory -Force $Output | Out-Null
      if ($Project -like '*Mcp.csproj') {
        Set-Content (Join-Path $Output 'JobRadar.Mcp.exe') 'exe'
      }
      elseif ($Project -like '*Worker.csproj') {
        Set-Content (Join-Path $Output 'appsettings.json') '{"Screening":{"Enabled":false,"Model":"m-1"},"Report":{"Top":200}}'
      }
      else {
        Set-Content (Join-Path $Output 'appsettings.json') '{"Web":{"WorkerPath":"","Url":"http://127.0.0.1:5080"}}'
      }
    }
  }

  It 'Publish_first_install_enables_screening_in_the_worker_settings' {
    & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out
    $j = Get-Content (Join-Path $script:Out 'worker\appsettings.json') -Raw | ConvertFrom-Json
    $j.Screening.Enabled | Should -BeTrue
    $j.Screening.Model | Should -Be 'm-1'
    $j.Report.Top | Should -Be 200
  }

  It 'Publish_keeps_an_existing_worker_settings_file_exactly' {
    & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out
    $f = Join-Path $script:Out 'worker\appsettings.json'
    $edited = '{"Screening":{"Enabled":false,"Model":"m-2","MaxRunUsd":1.25}}'
    [System.IO.File]::WriteAllText($f, $edited)
    & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out
    [System.IO.File]::ReadAllText($f) | Should -Be $edited
  }

  It 'Publish_failure_midway_puts_back_the_worker_settings' {
    & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out
    $f = Join-Path $script:Out 'worker\appsettings.json'
    $edited = '{"Screening":{"Enabled":true,"MaxRunUsd":2}}'
    [System.IO.File]::WriteAllText($f, $edited)
    Mock Invoke-JrDotnetPublish {
      Set-Content (Join-Path $Output 'appsettings.json') '{"default":true}'
      if ($Project -like '*Api.csproj') { throw 'boom' }
    }
    { & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out } | Should -Throw
    [System.IO.File]::ReadAllText($f) | Should -Be $edited
    Test-Path (Join-Path $script:Out 'appsettings.worker.bak') | Should -BeFalse
  }

  It 'Publish_copies_web_dist_into_api_wwwroot' {
    & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out
    Get-Content (Join-Path $script:Out 'api\wwwroot\index.html') | Should -Be '<html></html>'
    Test-Path (Join-Path $script:Out 'api\wwwroot\assets\app.js') | Should -BeTrue
    $global:JrNpm | Should -Be @('ci', 'run build')
    Should -Invoke Invoke-JrDotnetPublish -Times 1 -ParameterFilter { $Project -like '*JobRadar.Worker.csproj' -and $Output -eq (Join-Path $script:Out 'worker') -and $Configuration -eq 'Release' }
    Should -Invoke Invoke-JrDotnetPublish -Times 1 -ParameterFilter { $Project -like '*JobRadar.Api.csproj' -and $Output -eq (Join-Path $script:Out 'api') }
  }

  It 'Publish_sets_WorkerPath_to_the_published_worker' {
    & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out
    $j = Get-Content (Join-Path $script:Out 'api\appsettings.json') -Raw | ConvertFrom-Json
    $j.Web.WorkerPath | Should -Be (Join-Path $script:Out 'worker\jobradar.exe')
    $j.Web.Url | Should -Be 'http://127.0.0.1:5080'
  }

  It 'Publish_keeps_edited_settings_and_drops_stale_wwwroot_files' {
    & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out
    $f = Join-Path $script:Out 'api\appsettings.json'
    $j = Get-Content $f -Raw | ConvertFrom-Json
    $j | Add-Member -NotePropertyName AllowedHosts -NotePropertyValue 'localhost;box.example.ts.net' -Force
    $j | ConvertTo-Json -Depth 10 | Set-Content $f
    Set-Content (Join-Path $script:Out 'api\wwwroot\assets\old.js') 'old'
    & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out
    (Get-Content $f -Raw | ConvertFrom-Json).AllowedHosts | Should -Be 'localhost;box.example.ts.net'
    Test-Path (Join-Path $script:Out 'api\wwwroot\assets\old.js') | Should -BeFalse
  }

  It 'Publish_failure_midway_leaves_the_original_settings_in_place' {
    & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out
    $f = Join-Path $script:Out 'api\appsettings.json'
    $orig = '{"Web":{"WorkerPath":"x"},"ConnectionStrings":{"JobRadar":"keep-me"}}'
    Set-Content $f $orig
    Mock Invoke-JrDotnetPublish {
      Set-Content (Join-Path $Output 'appsettings.json') '{"default":true}'
      if ($Project -like '*Api.csproj') { throw 'boom' }
    }
    { & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out } | Should -Throw
    (Get-Content $f -Raw).Trim() | Should -Be $orig
    # Only the first, successful publish reached the mcp step.
    Should -Invoke Stop-JrMcpProcess -Times 1 -Exactly
    Should -Invoke Invoke-JrMcpbPack -Times 1 -Exactly
  }

  It 'Publish_refuses_while_the_app_is_running' {
    Mock Get-JrRunningAppProcess { @('JobRadar.Api') }
    { & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out } | Should -Throw '*JobRadar Web*'
    Should -Invoke Invoke-JrDotnetPublish -Times 0
    Should -Invoke Invoke-JrNpm -Times 0
  }

  It 'Publish_stops_only_mcp_processes_from_the_app_folder_before_the_mcp_step' {
    & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out
    $global:JrSteps | Should -Be @('publish JobRadar.Worker', 'publish JobRadar.Api', 'stop', 'publish JobRadar.Mcp', 'pack')
    Should -Invoke Stop-JrMcpProcess -Times 1 -ParameterFilter { $AppDir -eq $script:Out }
    Should -Invoke Invoke-JrDotnetPublish -Times 1 -ParameterFilter { $Project -like '*src\JobRadar.Mcp\JobRadar.Mcp.csproj' -and $Output -eq (Join-Path $script:Out 'mcp') -and $Configuration -eq 'Release' }
  }

  It 'Publish_retries_the_mcp_step_once_on_a_locked_file' {
    $global:JrMcpTries = 0
    Mock Invoke-JrDotnetPublish {
      $global:JrSteps.Add('publish ' + [System.IO.Path]::GetFileNameWithoutExtension($Project))
      New-Item -ItemType Directory -Force $Output | Out-Null
      if ($Project -like '*Mcp.csproj') {
        $global:JrMcpTries++
        if ($global:JrMcpTries -eq 1) { throw 'LOCKED: JobRadar.Mcp.dll is being used by another process' }
        Set-Content (Join-Path $Output 'JobRadar.Mcp.exe') 'exe'
      }
      else { Set-Content (Join-Path $Output 'appsettings.json') '{}' }
    }
    & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out
    $global:JrSteps | Should -Be @('publish JobRadar.Worker', 'publish JobRadar.Api', 'stop', 'publish JobRadar.Mcp', 'stop', 'publish JobRadar.Mcp', 'pack')
    Test-Path (Join-Path $script:Out 'job-radar-tracker.mcpb') | Should -BeTrue
  }

  It 'Publish_does_not_retry_the_mcp_step_on_other_failures' {
    Mock Invoke-JrDotnetPublish {
      New-Item -ItemType Directory -Force $Output | Out-Null
      if ($Project -like '*Mcp.csproj') { throw 'dotnet publish failed' }
      Set-Content (Join-Path $Output 'appsettings.json') '{}'
    }
    { & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out } | Should -Throw 'The MCP program was not updated*'
    Should -Invoke Invoke-JrDotnetPublish -Times 1 -Exactly -ParameterFilter { $Project -like '*Mcp.csproj' }
  }

  It 'Publish_reports_mcp_failure_after_worker_and_api_succeeded' {
    & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out
    $f = Join-Path $script:Out 'api\appsettings.json'
    $edited = '{"Web":{"WorkerPath":"x"},"AllowedHosts":"localhost;box.example.ts.net"}'
    [System.IO.File]::WriteAllText($f, $edited)
    Mock Invoke-JrDotnetPublish {
      New-Item -ItemType Directory -Force $Output | Out-Null
      if ($Project -like '*Mcp.csproj') { throw 'LOCKED: JobRadar.Mcp.exe is being used by another process' }
      Set-Content (Join-Path $Output 'appsettings.json') '{"default":true}'
    }
    { & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out } | Should -Throw 'The MCP program was not updated*'
    # Counts include the first, successful publish: one mcp step and one pack, then two failed mcp tries.
    Should -Invoke Invoke-JrDotnetPublish -Times 3 -Exactly -ParameterFilter { $Project -like '*Mcp.csproj' }
    Should -Invoke Invoke-JrMcpbPack -Times 1 -Exactly
    Test-Path (Join-Path $script:Out 'worker\appsettings.json') | Should -BeTrue
    Test-Path (Join-Path $script:Out 'api\wwwroot\index.html') | Should -BeTrue
    $j = Get-Content $f -Raw | ConvertFrom-Json
    $j.AllowedHosts | Should -Be 'localhost;box.example.ts.net'
    $j.Web.WorkerPath | Should -Be (Join-Path $script:Out 'worker\jobradar.exe')
    Test-Path (Join-Path $script:Out 'appsettings.api.bak') | Should -BeFalse
    Test-Path (Join-Path $script:Out 'appsettings.worker.bak') | Should -BeFalse
  }

  It 'Publish_writes_the_real_exe_path_into_the_staged_manifest_only' {
    $template = Join-Path $script:Repo 'src\JobRadar.Mcp\mcpb\manifest.template.json'
    $before = [System.IO.File]::ReadAllText($template)
    & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out
    [System.IO.File]::ReadAllText($template) | Should -Be $before
    $staged = Join-Path $script:Out 'mcpb-staging'
    $text = [System.IO.File]::ReadAllText((Join-Path $staged 'manifest.json'))
    $text | Should -Not -Match '__JOBRADAR_MCP_EXE__'
    $m = $text | ConvertFrom-Json
    $m.server.mcp_config.command | Should -BeLike '*\mcp\JobRadar.Mcp.exe'
    $m.server.mcp_config.command | Should -Be (Join-Path $script:Out 'mcp\JobRadar.Mcp.exe')
    $m.server.mcp_config.args | Should -Be @('--connection', '${user_config.connection_string}', '--file-folders', '${user_config.file_folders}')
    $m.name | Should -Be 'job-radar-tracker'
    Test-Path (Join-Path $staged 'README.md') | Should -BeTrue
  }

  It 'Publish_packs_the_bundle' {
    & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out
    Should -Invoke Invoke-JrMcpbPack -Times 1 -ParameterFilter {
      $StagingDir -eq (Join-Path $script:Out 'mcpb-staging') -and
      $Output -eq (Join-Path $script:Out 'job-radar-tracker.mcpb') -and
      $WebDir -eq (Join-Path $script:Repo 'web')
    }
    Test-Path (Join-Path $script:Out 'job-radar-tracker.mcpb') | Should -BeTrue
  }

  It 'Publish_still_refuses_when_the_web_app_runs' {
    Mock Get-JrRunningAppProcess { @('jobradar') }
    { & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out } | Should -Throw '*JobRadar Web*'
    Should -Invoke Stop-JrMcpProcess -Times 0
    Should -Invoke Invoke-JrDotnetPublish -Times 0
    Should -Invoke Invoke-JrMcpbPack -Times 0
  }

  It 'Publish_prints_the_follow_up_lines' {
    $lines = (& $script:Publish -RepoRoot $script:Repo -AppDir $script:Out 6>&1 | ForEach-Object { [string]$_ }) -join "`n"
    $lines | Should -Match '/mcp'
    $lines | Should -Match 'restart Claude Desktop'
    $lines | Should -Match 'job-radar-tracker\.mcpb'
    $lines | Should -Match ([regex]::Escape((Join-Path $script:Out 'mcp\JobRadar.Mcp.exe')))
  }
}

# The real process wrappers, with Get-Process and the stop cmdlets mocked: no real process is ever looked at or stopped.
Describe 'publish.ps1 process wrappers' {
  BeforeEach {
    $script:Repo = Join-Path $TestDrive 'repo'
    $script:Out = Join-Path $TestDrive 'out'
    Remove-Item $script:Repo, $script:Out -Recurse -Force -ErrorAction SilentlyContinue
    New-JrPublishRepo $script:Repo
    $global:JrStopped = [System.Collections.Generic.List[int]]::new()
    $out = $script:Out
    Mock Get-Process {
      @(
        [pscustomobject]@{ Name = 'JobRadar.Mcp'; Id = 101; Path = (Join-Path $out 'mcp\JobRadar.Mcp.exe') },
        [pscustomobject]@{ Name = 'JobRadar.Mcp'; Id = 102; Path = (Join-Path $out 'mcp\JobRadar.Mcp.exe') },
        [pscustomobject]@{ Name = 'JobRadar.Mcp'; Id = 103; Path = (Join-Path $out 'mcp-old\JobRadar.Mcp.exe') },
        [pscustomobject]@{ Name = 'JobRadar.Mcp'; Id = 104; Path = 'C:\elsewhere\mcp\JobRadar.Mcp.exe' },
        [pscustomobject]@{ Name = 'JobRadar.Mcp'; Id = 105; Path = $null },
        [pscustomobject]@{ Name = 'JobRadar.Api'; Id = 106; Path = 'C:\elsewhere\api\JobRadar.Api.exe' }
      )
    }
    Mock Stop-Process { foreach ($i in $Id) { $global:JrStopped.Add([int]$i) } }
    Mock Wait-Process { }
    Mock Invoke-JrNpm { }
    Mock Invoke-JrMcpbPack { }
    Mock Invoke-JrDotnetPublish {
      New-Item -ItemType Directory -Force $Output | Out-Null
      if ($Project -notlike '*Mcp.csproj') { Set-Content (Join-Path $Output 'appsettings.json') '{}' }
    }
    # Let the script define its own process wrappers for these tests; put the stubs back afterwards.
    $script:SavedStop = ${function:Stop-JrMcpProcess}
    $script:SavedRunning = ${function:Get-JrRunningAppProcess}
    Remove-Item function:Stop-JrMcpProcess, function:Get-JrRunningAppProcess
  }
  AfterEach {
    Set-Item function:Stop-JrMcpProcess $script:SavedStop
    Set-Item function:Get-JrRunningAppProcess $script:SavedRunning
  }

  It 'Publish_stops_only_mcp_processes_from_the_app_folder_and_does_not_refuse_over_them' {
    & $script:Publish -RepoRoot $script:Repo -AppDir $script:Out
    @($global:JrStopped) | Should -Be @(101, 102)
    Should -Invoke Invoke-JrDotnetPublish -Times 1 -ParameterFilter { $Project -like '*Mcp.csproj' }
  }
}

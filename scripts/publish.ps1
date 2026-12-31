#Requires -Version 7.2
<#
Publishes the Worker to <AppDir>\worker and the Api to <AppDir>\api (Release), builds web/ and
copies web\dist into <AppDir>\api\wwwroot, and points Web:WorkerPath in the published
api\appsettings.json at the published worker. An appsettings.json already in <AppDir>\api is kept
(only WorkerPath is rewritten), so edits such as AllowedHosts survive. An appsettings.json already in
<AppDir>\worker is kept exactly. On the first install the worker's settings get Screening:Enabled true, so
the nightly run screens (the repository default stays false for development and tests). Any failure puts
both kept files back.

Then the MCP program: it stops the JobRadar.Mcp processes started from <AppDir>\mcp (each open Claude Desktop and
Claude Code session runs one, and they lock its files), publishes it to <AppDir>\mcp (retrying once on a locked file),
writes the real exe path into a copy of the extension manifest under <AppDir>\mcpb-staging and packs
<AppDir>\job-radar-tracker.mcpb with the mcpb CLI from web/. If this step fails the worker and the web app stay
published and the script fails saying the MCP program was not updated. Nothing outside AppDir changes.
#>
[CmdletBinding()]
param(
  [string]$AppDir = (Join-Path $env:LOCALAPPDATA 'job-radar\app'),
  [string]$RepoRoot = [string](Resolve-Path (Join-Path $PSScriptRoot '..')),
  [string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'

# Wrapped so tests can replace them.
if (-not (Test-Path function:Get-JrRunningAppProcess)) {
  # Names of processes started from the published app folders (the web app or a worker run).
  function Get-JrRunningAppProcess {
    param($AppDir)
    $prefix = $AppDir.TrimEnd('\') + '\'
    @(Get-Process -ErrorAction SilentlyContinue |
      Where-Object { $_.Name -in 'JobRadar.Api', 'jobradar' -and $_.Path -and $_.Path.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase) } |
      ForEach-Object { $_.Name })
  }
}
if (-not (Test-Path function:Invoke-JrDotnetPublish)) {
  # A failure because a running program holds a file is reported with a message starting "LOCKED:".
  function Invoke-JrDotnetPublish {
    param($Project, $Output, $Configuration)
    $lines = @(dotnet publish $Project -c $Configuration -o $Output --nologo 2>&1 | ForEach-Object { $_ | Out-Host; [string]$_ })
    if ($LASTEXITCODE -ne 0) {
      $text = $lines -join "`n"
      if (@('being used by another process', 'MSB3021', 'MSB3026', 'MSB3027') | Where-Object { $text.Contains($_) }) {
        throw "LOCKED: a file under $Output is in use; dotnet publish failed for $Project"
      }
      throw "dotnet publish failed for $Project"
    }
  }
}
if (-not (Test-Path function:Stop-JrMcpProcess)) {
  # Stops the MCP program copies started from <AppDir>\mcp (Claude Desktop and Claude Code start them again on demand);
  # returns how many were stopped. Copies started from anywhere else are left alone.
  function Stop-JrMcpProcess {
    param($AppDir)
    $prefix = (Join-Path $AppDir 'mcp').TrimEnd('\') + '\'
    $procs = @(Get-Process -ErrorAction SilentlyContinue |
      Where-Object { $_.Name -eq 'JobRadar.Mcp' -and $_.Path -and $_.Path.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase) })
    foreach ($p in $procs) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    if ($procs.Count -gt 0) { Wait-Process -Id ($procs | ForEach-Object { $_.Id }) -Timeout 10 -ErrorAction SilentlyContinue }
    $procs.Count
  }
}
if (-not (Test-Path function:Invoke-JrMcpbPack)) {
  # Packs a staged extension folder with the mcpb CLI pinned in web/package.json.
  function Invoke-JrMcpbPack {
    param($StagingDir, $Output, $WebDir)
    Push-Location $WebDir
    try {
      npx --no mcpb pack $StagingDir $Output
      if ($LASTEXITCODE -ne 0) { throw "mcpb pack failed for $StagingDir" }
    } finally { Pop-Location }
  }
}
if (-not (Test-Path function:Invoke-JrNpm)) {
  function Invoke-JrNpm {
    param($WebDir, [string[]]$NpmArgs)
    Push-Location $WebDir
    try {
      npm @NpmArgs
      if ($LASTEXITCODE -ne 0) { throw "npm $($NpmArgs -join ' ') failed" }
    } finally { Pop-Location }
  }
}

$AppDir = [System.IO.Path]::GetFullPath($AppDir)
$workerOut = Join-Path $AppDir 'worker'
$apiOut = Join-Path $AppDir 'api'
$settings = Join-Path $apiOut 'appsettings.json'
$backup = Join-Path $AppDir 'appsettings.api.bak'
$workerSettings = Join-Path $workerOut 'appsettings.json'
$workerBackup = Join-Path $AppDir 'appsettings.worker.bak'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$webDir = Join-Path $RepoRoot 'web'

$running = @(Get-JrRunningAppProcess -AppDir $AppDir)
if ($running.Count -gt 0) {
  throw "Stop JobRadar Web first (and wait for any run to finish): $($running -join ', ') is still running from $AppDir. In Task Scheduler end the JobRadar Web task, then publish again and start it."
}

Invoke-JrNpm -WebDir $webDir -NpmArgs @('ci')
Invoke-JrNpm -WebDir $webDir -NpmArgs @('run', 'build')

# The published settings hold the user's edits (connection string, AllowedHosts). Keep a copy on disk
# until the whole publish has succeeded; any failure puts it back.
$kept = $null
if (Test-Path -LiteralPath $settings) {
  $kept = [System.IO.File]::ReadAllText($settings)
  New-Item -ItemType Directory -Force $AppDir | Out-Null
  [System.IO.File]::WriteAllText($backup, $kept, $utf8)
}
# The worker's settings hold what the runs need (Screening:Enabled, budgets): kept the same way, byte for byte.
$keptWorker = $null
if (Test-Path -LiteralPath $workerSettings) {
  $keptWorker = [System.IO.File]::ReadAllText($workerSettings)
  New-Item -ItemType Directory -Force $AppDir | Out-Null
  [System.IO.File]::WriteAllText($workerBackup, $keptWorker, $utf8)
}
$ok = $false
try {
  Invoke-JrDotnetPublish -Project (Join-Path $RepoRoot 'src\JobRadar.Worker\JobRadar.Worker.csproj') -Output $workerOut -Configuration $Configuration
  Invoke-JrDotnetPublish -Project (Join-Path $RepoRoot 'src\JobRadar.Api\JobRadar.Api.csproj') -Output $apiOut -Configuration $Configuration

  $wwwroot = Join-Path $apiOut 'wwwroot'
  if (Test-Path -LiteralPath $wwwroot) { Remove-Item -LiteralPath $wwwroot -Recurse -Force }
  New-Item -ItemType Directory -Force $wwwroot | Out-Null
  Copy-Item -Path (Join-Path $webDir 'dist\*') -Destination $wwwroot -Recurse -Force

  $text = if ($null -ne $kept) { $kept } else { [System.IO.File]::ReadAllText($settings) }
  $json = $text | ConvertFrom-Json
  if (-not $json.Web) { $json | Add-Member -NotePropertyName Web -NotePropertyValue ([pscustomobject]@{}) }
  $json.Web | Add-Member -NotePropertyName WorkerPath -NotePropertyValue (Join-Path $workerOut 'jobradar.exe') -Force
  [System.IO.File]::WriteAllText($settings, ($json | ConvertTo-Json -Depth 10), $utf8)

  if ($null -ne $keptWorker) {
    [System.IO.File]::WriteAllText($workerSettings, $keptWorker, $utf8)
  }
  else {
    # First install: the scheduled run must screen, or no job ever gets a score and the inbox stays empty.
    $w = [System.IO.File]::ReadAllText($workerSettings) | ConvertFrom-Json
    if (-not $w.Screening) { $w | Add-Member -NotePropertyName Screening -NotePropertyValue ([pscustomobject]@{}) }
    $w.Screening | Add-Member -NotePropertyName Enabled -NotePropertyValue $true -Force
    [System.IO.File]::WriteAllText($workerSettings, ($w | ConvertTo-Json -Depth 10), $utf8)
  }
  $ok = $true
}
finally {
  if ($null -ne $kept) {
    if (-not $ok) {
      New-Item -ItemType Directory -Force $apiOut | Out-Null
      [System.IO.File]::WriteAllText($settings, $kept, $utf8)
      Write-Warning "Publish failed; your api\appsettings.json was put back."
    }
    Remove-Item -LiteralPath $backup -Force -ErrorAction SilentlyContinue
  }
  if ($null -ne $keptWorker) {
    if (-not $ok) {
      New-Item -ItemType Directory -Force $workerOut | Out-Null
      [System.IO.File]::WriteAllText($workerSettings, $keptWorker, $utf8)
      Write-Warning "Publish failed; your worker\appsettings.json was put back."
    }
    Remove-Item -LiteralPath $workerBackup -Force -ErrorAction SilentlyContinue
  }
}

Write-Host "Published the worker and the web app to $AppDir"

# The MCP program and the Claude Desktop extension bundle. Runs only after the worker and the web app are published
# and their settings are settled, so a failure here never touches them.
$mcpOut = Join-Path $AppDir 'mcp'
$mcpExe = Join-Path $mcpOut 'JobRadar.Mcp.exe'
$mcpProject = Join-Path $RepoRoot 'src\JobRadar.Mcp\JobRadar.Mcp.csproj'
$templateDir = Join-Path $RepoRoot 'src\JobRadar.Mcp\mcpb'
$staging = Join-Path $AppDir 'mcpb-staging'
$bundle = Join-Path $AppDir 'job-radar-tracker.mcpb'
try {
  $stopped = Stop-JrMcpProcess -AppDir $AppDir
  if ($stopped -gt 0) { Write-Host "Stopped $stopped running copies of the MCP program." }
  try {
    Invoke-JrDotnetPublish -Project $mcpProject -Output $mcpOut -Configuration $Configuration
  }
  catch {
    if (-not ([string]$_.Exception.Message).StartsWith('LOCKED:')) { throw }
    # A Claude session started a copy again between the stop and the publish: stop again and retry once.
    Stop-JrMcpProcess -AppDir $AppDir | Out-Null
    Invoke-JrDotnetPublish -Project $mcpProject -Output $mcpOut -Configuration $Configuration
  }

  # The repo template has no paths; the staged copy gets the real exe path (Claude Desktop does not expand ${HOME}).
  $template = [System.IO.File]::ReadAllText((Join-Path $templateDir 'manifest.template.json'))
  $placeholder = '"__JOBRADAR_MCP_EXE__"'
  if (([regex]::Matches($template, [regex]::Escape($placeholder), 'CultureInvariant', [timespan]::FromMilliseconds(100))).Count -ne 1) {
    throw "manifest.template.json must contain $placeholder exactly once"
  }
  $manifest = $template.Replace($placeholder, (ConvertTo-Json -InputObject $mcpExe -Compress))
  $version = ($manifest | ConvertFrom-Json).version
  if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
  New-Item -ItemType Directory -Force $staging | Out-Null
  [System.IO.File]::WriteAllText((Join-Path $staging 'manifest.json'), $manifest, $utf8)
  Copy-Item -LiteralPath (Join-Path $templateDir 'README.md') -Destination (Join-Path $staging 'README.md') -Force

  Invoke-JrMcpbPack -StagingDir $staging -Output $bundle -WebDir $webDir
}
catch {
  $why = [string]$_.Exception.Message
  if ($why.StartsWith('LOCKED: ')) { $why = $why.Substring(8) }
  throw "The MCP program was not updated: $($why.TrimEnd('.')). The worker and the web app are published. Close Claude Desktop and any Claude Code sessions, then run publish again."
}

Write-Host "Published to $AppDir"
Write-Host "MCP program: $mcpExe"
Write-Host "Claude Desktop extension: $bundle (manifest version $version)"
Write-Host "Next: in each open Claude Code session run /mcp to reconnect job-radar; restart Claude Desktop (or turn the"
Write-Host "Job Radar tracker extension off and on); reinstall job-radar-tracker.mcpb only when its manifest version changed."

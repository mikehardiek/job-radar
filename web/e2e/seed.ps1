<#
Prepares the end-to-end smoke test (run by e2e/global-setup.ts; see docs/web.md):
  1. publishes the Worker and the Api (Debug) to web/e2e/.out and builds web/ into the Api's wwwroot,
  2. creates a fresh LocalDB database JobRadarE2E_<guid> and migrates it with the published worker,
  3. runs e2e/seed.sql (invented jobs, descriptions, verdicts and a succeeded run),
  4. creates the login user with the test password on stdin and writes the database name and connection
     to web/e2e/.secrets/state.json.
-Drop -Database <name> drops that scratch database. Only (localdb)\MSSQLLocalDB and names starting with
JobRadarE2E_ are ever created or dropped, so this can never touch the real database.
Needs sqlcmd on PATH (it ships with SQL Server LocalDB and Visual Studio).
#>
[CmdletBinding()]
param(
  [switch]$Drop,
  [string]$Database,
  [string]$UserName = 'e2e-user',
  [switch]$SkipBuild
)
$ErrorActionPreference = 'Stop'

$server = '(localdb)\MSSQLLocalDB'
$webDir = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$repo = [System.IO.Path]::GetFullPath((Join-Path $webDir '..'))
$out = Join-Path $PSScriptRoot '.out'
$secrets = Join-Path $PSScriptRoot '.secrets'
$namePattern = '^JobRadarE2E_[0-9a-f]{32}$'

function Invoke-Sql {
  param([string]$Db, [string]$Query, [string]$File)
  $sqlArgs = @('-S', $server, '-d', $Db, '-E', '-b', '-I', '-f', '65001', '-h', '-1', '-W')
  if ($File) { $sqlArgs += @('-i', $File) } else { $sqlArgs += @('-Q', "SET NOCOUNT ON; $Query") }
  $result = & sqlcmd @sqlArgs
  if ($LASTEXITCODE -ne 0) { throw "sqlcmd failed on $Db (exit $LASTEXITCODE): $result" }
  $result
}

function Remove-ScratchDatabase([string]$Name) {
  if ($Name -notmatch $namePattern) { throw "Refusing to drop '$Name': not a smoke-test database." }
  Invoke-Sql -Db 'master' -Query "IF DB_ID(N'$Name') IS NOT NULL BEGIN ALTER DATABASE [$Name] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$Name]; END" | Out-Null
}

if (-not (Get-Command sqlcmd -ErrorAction SilentlyContinue)) { throw 'sqlcmd is not on PATH; install the SQL Server command-line tools.' }

if ($Drop) {
  Remove-ScratchDatabase $Database
  Write-Host "Dropped $Database."
  exit 0
}

$password = $env:E2E_TEST_PASSWORD
if ([string]::IsNullOrEmpty($password)) { throw 'E2E_TEST_PASSWORD is not set (global-setup.ts sets it).' }

# Leftovers of an interrupted run.
$stale = @(Invoke-Sql -Db 'master' -Query "SELECT name FROM sys.databases WHERE name LIKE N'JobRadarE2E[_]%'" |
  ForEach-Object { "$_".Trim() } | Where-Object { $_ -match $namePattern })
foreach ($name in $stale) { Remove-ScratchDatabase $name; Write-Host "Dropped stale $name." }

$workerExe = Join-Path $out 'worker\jobradar.exe'
$apiDir = Join-Path $out 'api'
if (-not $SkipBuild) {
  foreach ($p in @(@('src\JobRadar.Worker\JobRadar.Worker.csproj', 'worker'), @('src\JobRadar.Api\JobRadar.Api.csproj', 'api'))) {
    dotnet publish (Join-Path $repo $p[0]) -c Debug -o (Join-Path $out $p[1]) --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $($p[0])" }
  }
  Push-Location $webDir
  try {
    npm run build
    if ($LASTEXITCODE -ne 0) { throw 'npm run build failed' }
  } finally { Pop-Location }
  $wwwroot = Join-Path $apiDir 'wwwroot'
  if (Test-Path -LiteralPath $wwwroot) { Remove-Item -LiteralPath $wwwroot -Recurse -Force }
  New-Item -ItemType Directory -Force $wwwroot | Out-Null
  Copy-Item -Path (Join-Path $webDir 'dist\*') -Destination $wwwroot -Recurse -Force
}
foreach ($f in @($workerExe, (Join-Path $apiDir 'JobRadar.Api.exe'), (Join-Path $apiDir 'wwwroot\index.html'))) {
  if (-not (Test-Path -LiteralPath $f)) { throw "Missing $f; run without -SkipBuild." }
}

$database = "JobRadarE2E_$([guid]::NewGuid().ToString('N'))"
$connection = "Server=$server;Database=$database;Integrated Security=True;TrustServerCertificate=True"
$ok = $false
try {
  & $workerExe db migrate --connection $connection
  if ($LASTEXITCODE -ne 0) { throw "jobradar db migrate failed (exit $LASTEXITCODE)" }

  Invoke-Sql -Db $database -File (Join-Path $PSScriptRoot 'seed.sql') | Out-Null

  "$password`n$password`n" | & $workerExe user create --name $UserName --connection $connection | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "jobradar user create failed (exit $LASTEXITCODE)" }

  New-Item -ItemType Directory -Force $secrets | Out-Null
  $utf8 = New-Object System.Text.UTF8Encoding($false)
  $state = [ordered]@{
    database   = $database
    connection = $connection
    apiExe     = Join-Path $apiDir 'JobRadar.Api.exe'
    keysPath   = Join-Path $out 'keys'
  }
  [System.IO.File]::WriteAllText((Join-Path $secrets 'state.json'), ($state | ConvertTo-Json), $utf8)
  $ok = $true
  Write-Host "Seeded $database."
} finally {
  if (-not $ok) { Remove-ScratchDatabase $database }
}

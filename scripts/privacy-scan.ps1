#requires -Version 7
<#
.SYNOPSIS
  Scans git content for personal patterns that must never be committed.
.DESCRIPTION
  Modes: Staged (index blobs), CommitMsg (message file), Push (every commit,
  ref name and tag object in the pushed ranges), Tree (all tracked files and
  gitlinks at HEAD), History (all history, every ref name and tag object).
  Patterns: one regex per line, case-insensitive; a line may start with (?-i)
  to be case-sensitive. Blank lines and # comments are ignored. A scanned line
  containing "privacy:allow" is skipped (false positives only).
  Exit codes: 0 clean, 1 match, 2 no patterns or the scan cannot run safely.
  Output is path:line only, never the matched text. A path or ref name that
  matches is printed as "<path matched> sha256:<12 hex>" unless -ShowPaths.
.PARAMETER PushRanges
  Push mode: "<remote_sha>..<local_sha>" items, comma or space separated.
.PARAMETER PushRefs
  Push mode: the local and remote ref names being pushed, space separated
  (ref names cannot contain spaces). Each is checked like a path.
.PARAMETER Remote
  Push mode: the remote being pushed to. A new branch skips only commits
  already on that remote's tracking refs.
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)][ValidateSet('Staged', 'CommitMsg', 'Push', 'Tree', 'History')][string]$Mode,
  [string]$MessageFile,
  [string[]]$PushRanges,
  [string[]]$PushRefs,
  [string]$Remote,
  [string]$PatternFile = (Join-Path $env:APPDATA 'job-radar\privacy-patterns.txt'),
  [string]$PatternsFromEnv,
  [switch]$ShowPaths
)

$ErrorActionPreference = 'Stop'
# An unexpected .NET or PowerShell error must never look like a match (1) or a
# pass (0), and its text may contain a path.
trap { Write-Output 'privacy-scan: internal error (details not shown).'; exit 2 }
$AllowedBinary = '.png', '.jpg', '.jpeg', '.gif', '.ico', '.woff2'
$AllowMarker = 'privacy:allow'
$Utf8 = [System.Text.UTF8Encoding]::new($false)
$Cwd = (Get-Location).Path
$RecordStart = [char]1   # char overloads of StartsWith/IndexOf compare ordinally
$NewlineSplit = "`r?`n"
$GitlinkMode = 0xE000   # S_IFGITLINK (git file mode, octal in raw diff output)

# Config that would change the shape of diff or log text is pinned here, so the
# parser below sees the same layout whatever the user's or repo's git config says.
$DiffConfig = @(
  '-c', 'diff.noprefix=false', '-c', 'log.showRoot=true', '-c', 'log.showSignature=false',
  '-c', 'diff.relative=false', '-c', 'diff.interHunkContext=0', '-c', 'i18n.logOutputEncoding=UTF-8',
  '-c', 'diff.submodule=short'
)
$DiffFlags = @('--no-color', '--no-textconv', '--no-ext-diff', '--src-prefix=a/', '--dst-prefix=b/', '--no-renames')

# ---------- patterns ----------
$rawLines = @()
if ($PatternFile -and (Test-Path -LiteralPath $PatternFile -PathType Leaf)) {
  $rawLines += [System.IO.File]::ReadAllLines($PatternFile)
}
if ($PatternsFromEnv) {
  $envValue = [Environment]::GetEnvironmentVariable($PatternsFromEnv)
  if ($envValue) { $rawLines += $envValue -split $NewlineSplit }
}
$Patterns = [System.Collections.Generic.List[regex]]::new()
foreach ($l in $rawLines) {
  $t = $l.Trim()
  if ($t -eq '' -or $t.StartsWith('#')) { continue }
  try { $Patterns.Add([regex]::new($t, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)) }
  catch { Write-Output 'privacy-scan: invalid pattern in pattern source (not shown).'; exit 2 }
}
if ($Patterns.Count -eq 0) {
  Write-Output "privacy-scan: no patterns available (looked for pattern file '$PatternFile'$(if ($PatternsFromEnv) { " and env var '$PatternsFromEnv'" })). Refusing to pass."
  exit 2
}

# ---------- helpers ----------
$Hits = [System.Collections.Generic.List[string]]::new()
$AllowedCount = 0

function Stop-Scan([string]$Message) {
  Write-Output "privacy-scan: $Message"
  exit 2
}

# The git subcommand in an argument list (skips "-c <name=value>" pairs).
function Get-GitSubcommand([string[]]$GitArgs) {
  for ($i = 0; $i -lt $GitArgs.Count; $i++) {
    if ($GitArgs[$i] -eq '-c') { $i++; continue }
    return $GitArgs[$i]
  }
  return '(none)'
}

function Invoke-GitBytes {
  param([string[]]$GitArgs, [switch]$AllowFail, [string]$InputText)
  $psi = [System.Diagnostics.ProcessStartInfo]::new('git')
  foreach ($a in $GitArgs) { $psi.ArgumentList.Add($a) }
  $psi.WorkingDirectory = $Cwd
  # Scan the objects a push really sends, not what refs/replace/* substitutes.
  $psi.Environment['GIT_NO_REPLACE_OBJECTS'] = '1'
  $psi.RedirectStandardOutput = $true
  $psi.RedirectStandardError = $true
  $psi.UseShellExecute = $false
  if ($InputText) { $psi.RedirectStandardInput = $true; $psi.StandardInputEncoding = $Utf8 }
  $p = [System.Diagnostics.Process]::Start($psi)
  $errTask = $p.StandardError.ReadToEndAsync()
  # Only used for --stdin revision lists, which git reads in full before writing output.
  if ($InputText) { $p.StandardInput.Write($InputText); $p.StandardInput.Close() }
  $ms = [System.IO.MemoryStream]::new()
  $p.StandardOutput.BaseStream.CopyTo($ms)
  $p.WaitForExit()
  if ($p.ExitCode -ne 0 -and -not $AllowFail) {
    Stop-Scan "git $(Get-GitSubcommand $GitArgs) failed (exit $($p.ExitCode))."
  }
  , $ms.ToArray()
}

function Invoke-GitText {
  param([string[]]$GitArgs, [switch]$AllowFail, [string]$InputText)
  $b = Invoke-GitBytes -GitArgs (@('-c', 'core.quotepath=false') + $GitArgs) -AllowFail:$AllowFail -InputText $InputText
  $Utf8.GetString($b)
}

# One long-lived `git cat-file --batch` reads objects by id: raw bytes, no
# textconv, no filters.
$script:Batch = $null
function Read-BatchLine([System.IO.Stream]$Stream) {
  $buf = [System.IO.MemoryStream]::new()
  while ($true) {
    $c = $Stream.ReadByte()
    if ($c -lt 0) { Stop-Scan 'git cat-file ended early.' }
    if ($c -eq 10) { break }
    $buf.WriteByte([byte]$c)
  }
  $Utf8.GetString($buf.ToArray())
}

# Returns @{ Type; Bytes } for an object id. A missing object is exit 2.
function Read-Object([string]$ObjectId) {
  if (-not $script:Batch) {
    $psi = [System.Diagnostics.ProcessStartInfo]::new('git')
    foreach ($a in 'cat-file', '--batch') { $psi.ArgumentList.Add($a) }
    $psi.WorkingDirectory = $Cwd
    $psi.Environment['GIT_NO_REPLACE_OBJECTS'] = '1'
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardInputEncoding = $Utf8
    $psi.UseShellExecute = $false
    $script:Batch = [System.Diagnostics.Process]::Start($psi)
    $script:BatchErr = $script:Batch.StandardError.ReadToEndAsync()
  }
  $script:Batch.StandardInput.Write("$ObjectId`n")
  $script:Batch.StandardInput.Flush()
  $out = $script:Batch.StandardOutput.BaseStream
  $header = Read-BatchLine $out
  if ($header -notmatch '^[0-9a-f]+ ([a-z]+) (\d+)$') { Stop-Scan "cannot read object $ObjectId." }
  $type = $Matches[1]
  $size = [long]$Matches[2]
  if ($size -gt [int]::MaxValue) { Stop-Scan "object $ObjectId is too large to scan." }
  $bytes = [byte[]]::new([int]$size)
  $read = 0
  while ($read -lt $size) {
    $n = $out.Read($bytes, $read, [int]$size - $read)
    if ($n -le 0) { Stop-Scan 'git cat-file ended early.' }
    $read += $n
  }
  [void]$out.ReadByte()   # trailing LF
  [pscustomobject]@{ Type = $type; Bytes = $bytes }
}

function Get-BlobBytes([string]$ObjectId) {
  if ($ObjectId -match '^0+$') { return , [byte[]]::new(0) }   # no object recorded (e.g. intent-to-add)
  $o = Read-Object $ObjectId
  if ($o.Type -ne 'blob') { Stop-Scan "object $ObjectId is a $($o.Type), not a blob." }
  , $o.Bytes
}

function Close-Batch {
  if ($script:Batch) { $script:Batch.StandardInput.Close(); $script:Batch.WaitForExit() }
}

function Test-Line([string]$Text) {
  if ($Text.Contains($AllowMarker)) { $script:AllowedCount++; return $false }
  foreach ($p in $Patterns) { if ($p.IsMatch($Text)) { return $true } }
  return $false
}

function Test-PathName([string]$Path) {
  foreach ($p in $Patterns) { if ($p.IsMatch($Path)) { return $true } }
  return $false
}

function Get-PathHash([string]$Path) {
  $h = [System.Security.Cryptography.SHA256]::HashData($Utf8.GetBytes($Path))
  [System.Convert]::ToHexString($h).Substring(0, 12).ToLowerInvariant()
}

# A path (or ref name) as it may appear in output: hashed when it matches.
function Format-Path([string]$Path) {
  if ($ShowPaths -or -not (Test-PathName $Path)) { return $Path }
  "<path matched> sha256:$(Get-PathHash $Path)"
}

function Add-Hit([string]$Label, $Line = $null) { $script:Hits.Add($(if ($null -eq $Line) { $Label } else { "${Label}:$Line" })) }

# Reports a path or ref name that matches. $Prefix is e.g. "commit:<sha> " or "ref ".
function Test-PathHit([string]$Prefix, [string]$Path) {
  if (-not (Test-PathName $Path)) { return }
  if ($ShowPaths) { Add-Hit "$Prefix<path matched> $Path" }
  else { Add-Hit "$Prefix<path matched> sha256:$(Get-PathHash $Path)" }
}

# Decodes bytes; returns $null for binary (NUL bytes, no BOM).
function ConvertFrom-ScanBytes([byte[]]$b) {
  if ($b.Length -ge 3 -and $b[0] -eq 0xEF -and $b[1] -eq 0xBB -and $b[2] -eq 0xBF) { return $Utf8.GetString($b, 3, $b.Length - 3) }
  # UTF-32 LE (FF FE 00 00) must be checked first: its BOM starts with the UTF-16 LE BOM.
  if ($b.Length -ge 4 -and $b[0] -eq 0xFF -and $b[1] -eq 0xFE -and $b[2] -eq 0 -and $b[3] -eq 0) { return [System.Text.Encoding]::UTF32.GetString($b, 4, $b.Length - 4) }
  if ($b.Length -ge 2 -and $b[0] -eq 0xFF -and $b[1] -eq 0xFE) { return [System.Text.Encoding]::Unicode.GetString($b, 2, $b.Length - 2) }
  if ($b.Length -ge 2 -and $b[0] -eq 0xFE -and $b[1] -eq 0xFF) { return [System.Text.Encoding]::BigEndianUnicode.GetString($b, 2, $b.Length - 2) }
  if ([Array]::IndexOf($b, [byte]0) -ge 0) { return $null }
  $Utf8.GetString($b)
}

function Test-BinaryPolicy([string]$Label, [string]$Path) {
  $ext = [System.IO.Path]::GetExtension($Path).ToLowerInvariant()
  if ($AllowedBinary -notcontains $ext) { Add-Hit $Label 'binary-not-allowed' }
}

# Scans file content. $Label is the output prefix, $Path decides binary policy.
function Test-Content([byte[]]$Bytes, [string]$Label, [string]$Path) {
  $text = ConvertFrom-ScanBytes $Bytes
  if ($null -eq $text) { Test-BinaryPolicy $Label $Path; return }
  $n = 0
  foreach ($line in $text -split "\r\n|\n|\r") {
    $n++
    if (Test-Line $line) { Add-Hit $Label $n }
  }
}

# Checks the entries of `git diff-tree -r -z` or `git diff --raw -z` output
# (no renames): every added or changed path, gitlinks included, and the blob
# behind it, read by object id. $Covered holds "<commit>`0<path>" keys whose
# added lines the diff text already scanned; for those only the binary policy
# runs. $null means scan every blob in full.
function Test-RawEntries([string]$Raw, [string]$Prefix, [string]$Commit, $Covered) {
  $parts = $Raw -split "`0"
  $i = 0
  while ($i -lt $parts.Count -and $parts[$i] -ne '') {
    if ($i + 1 -ge $parts.Count -or $parts[$i] -notmatch '^:(\d{6}) (\d{6}) ([0-9a-f]+) ([0-9a-f]+) ([A-Z])\d*$') {
      Stop-Scan "unexpected raw diff output$(if ($Commit) { " for commit:$Commit" })."
    }
    $newMode = $Matches[2]; $newId = $Matches[4]; $status = $Matches[5]
    $path = $parts[$i + 1]
    $i += 2
    if ($status -eq 'D') { continue }
    Test-PathHit $Prefix $path
    if ([Convert]::ToInt32($newMode, 8) -eq $GitlinkMode) { continue }   # a commit id, no blob
    $label = "$Prefix$(Format-Path $path)"
    $bytes = Get-BlobBytes $newId
    if ($null -ne $Covered -and $Covered.Contains("$Commit`0$path")) {
      if ($null -eq (ConvertFrom-ScanBytes $bytes)) { Test-BinaryPolicy $label $path }
    }
    else { Test-Content $bytes $label $path }
  }
}

# Checks every path (gitlinks included) and blob in a tree, recursively.
function Test-TreeEntries([string]$Treeish, [string]$Prefix) {
  foreach ($e in (Invoke-GitText @('ls-tree', '-r', '-z', '--full-tree', $Treeish)) -split "`0") {
    if ($e -eq '') { continue }
    if ($e -notmatch '(?s)^\d+ (blob|commit) ([0-9a-f]+)\t(.+)$') { Stop-Scan 'unexpected ls-tree output; cannot scan it safely.' }
    $type = $Matches[1]; $id = $Matches[2]; $path = $Matches[3]
    Test-PathHit $Prefix $path
    if ($type -eq 'blob') { Test-Content (Get-BlobBytes $id) "$Prefix$(Format-Path $path)" $path }
  }
}

# Scans a tag object's name, tagger, other headers and message; returns the id it points to.
function Test-TagBytes([string]$ObjectId, [byte[]]$Bytes) {
  $next = $null; $inMessage = $false; $n = 0
  foreach ($l in $Utf8.GetString($Bytes) -split $NewlineSplit) {
    if (-not $inMessage) {
      if ($l -eq '') { $inMessage = $true }
      elseif ($l -match '^object ([0-9a-f]+)$') { $next = $Matches[1] }
      elseif ($l -match '^tag (.*)$') { Test-PathHit "tag:$ObjectId name " $Matches[1] }
      elseif ($l.StartsWith('tagger ')) { if (Test-Line $l) { Add-Hit "tag:$ObjectId tagger" } }
      elseif (Test-Line $l) { Add-Hit "tag:$ObjectId header" }
      continue
    }
    $n++
    if (Test-Line $l) { Add-Hit "tag:$ObjectId message" $n }
  }
  if (-not $next) { Stop-Scan "tag:$ObjectId has no object line." }
  $next
}

# Scans what a ref or pushed id points at. Tags are scanned and followed; a
# blob is scanned as content; a tree has every path and blob checked. Returns
# $true when the chain ends at a commit (the caller scans commits), and exits 2
# for any other object type.
function Test-RefTarget([string]$ObjectId) {
  while ($true) {
    $o = Read-Object $ObjectId
    switch ($o.Type) {
      'commit' { return $true }
      'tag' { $ObjectId = Test-TagBytes $ObjectId $o.Bytes }
      'blob' { Test-Content $o.Bytes "object:$ObjectId" ''; return $false }
      'tree' { Test-TreeEntries $ObjectId "object:$ObjectId "; return $false }
      default { Stop-Scan "object $ObjectId has type $($o.Type); cannot scan it safely." }
    }
  }
}

# The encoding a commit's identity lines and message are written in: its
# top-level `encoding` header when present (i18n.commitEncoding), else UTF-8.
# A name .NET does not know, or one that is not ASCII-compatible (so the
# header lines themselves would not decode), cannot be scanned safely: exit 2.
# The name is not printed; it is commit content.
function Get-CommitEncoding([string]$Sha, [byte[]]$Bytes) {
  $name = $null
  foreach ($l in $Utf8.GetString($Bytes) -split "`n") {
    if ($l -eq '') { break }
    if ($l -match '^encoding (.*)$') { $name = $Matches[1].Trim(); break }
  }
  if ($null -eq $name -or $name -match '^(?i)utf-?8$') { return $Utf8 }
  try { $enc = [System.Text.Encoding]::GetEncoding($name) }
  catch { Stop-Scan "commit:$Sha has an encoding header this scan does not know; cannot scan it safely." }
  $ascii = [byte[]](0x20..0x7E)
  if ($enc.GetString($ascii) -cne $Utf8.GetString($ascii)) {
    Stop-Scan "commit:$Sha has an encoding header that is not ASCII-compatible; cannot scan it safely."
  }
  $enc
}

# Scans a raw commit object: author, committer, every other header (mergetag,
# encoding, gpgsig, ...) and the message, decoded with the commit's encoding.
# It is read by id, so message bytes cannot affect how anything else is parsed.
function Test-CommitObject([string]$Sha) {
  $o = Read-Object $Sha
  if ($o.Type -ne 'commit') { Stop-Scan "object $Sha is a $($o.Type), not a commit." }
  $encoding = Get-CommitEncoding $Sha $o.Bytes
  $inMessage = $false; $n = 0
  foreach ($l in $encoding.GetString($o.Bytes) -split "`n") {
    if (-not $inMessage) {
      if ($l -eq '') { $inMessage = $true }
      elseif ($l -match '^(tree|parent) [0-9a-f]+$') { }
      elseif ($l.StartsWith('author ')) { if (Test-Line $l) { Add-Hit "commit:$Sha author" } }
      elseif ($l.StartsWith('committer ')) { if (Test-Line $l) { Add-Hit "commit:$Sha committer" } }
      elseif (Test-Line $l) { Add-Hit "commit:$Sha header" }
      continue
    }
    $n++
    if (Test-Line $l) { Add-Hit "commit:$Sha message" $n }
  }
}

function Stop-QuotedPath([string]$Sha) {
  Stop-Scan "commit:$Sha has a path git quotes (special characters); cannot scan it safely."
}

# Scans the commits $RevArgs selects:
# 1. Each raw commit object (identity, headers, message), read by id.
# 2. `git log -p` with only the commit id in its format: the added lines of
#    every file git shows as a text diff. No message text is in this output,
#    so commit content cannot fake a record or a diff header.
# 3. `git diff-tree` per commit: every added or changed path (empty files and
#    gitlinks included), the binary policy, and the full blob of every file the
#    diff text did not show (binaries, -diff files, UTF-16/32).
# $StdinRevs: a newline-separated list of tips passed to both rev-list and log
# with --stdin, so both see the same snapshot even while refs move.
function Test-Log([string[]]$RevArgs, [string]$StdinRevs) {
  if ($StdinRevs) { $RevArgs = @($RevArgs) + '--stdin' }
  $commits = [ordered]@{}
  foreach ($l in (Invoke-GitText (@('rev-list', '--parents') + $RevArgs) -InputText $StdinRevs) -split $NewlineSplit) {
    if ($l -eq '') { continue }
    if ($l -notmatch '^[0-9a-f]+( [0-9a-f]+)*$') { Stop-Scan 'unexpected rev-list output.' }
    $ids = $l -split ' '
    $commits[$ids[0]] = if ($ids.Count -gt 1) { $ids[1] } else { $null }
  }
  if ($commits.Count -eq 0) { return }

  foreach ($c in $commits.Keys) { Test-CommitObject $c }

  $covered = [System.Collections.Generic.HashSet[string]]::new()
  $seen = [System.Collections.Generic.HashSet[string]]::new()
  # first-parent: a merge commit is diffed against its first parent, so lines that only a
  # merge resolution introduces are scanned too (git log -p shows no merge diff by default).
  $text = Invoke-GitText ($DiffConfig + @('log', '-p', '-U0', '--inter-hunk-context=0', '--diff-merges=first-parent') + $DiffFlags + @('--format=%x01%H') + $RevArgs) -InputText $StdinRevs
  $sha = ''; $path = $null; $newLine = 0; $inHeader = $false
  foreach ($line in $text -split $NewlineSplit) {
    if ($line.StartsWith($RecordStart)) {
      $sha = $line.Substring(1)
      if (-not $commits.Contains($sha)) { Stop-Scan 'git log printed a commit record the scan cannot read.' }
      [void]$seen.Add($sha)
      $path = $null; $inHeader = $false
      continue
    }
    if ($line.StartsWith('diff --git ')) { $path = $null; $inHeader = $true; continue }
    if ($inHeader) {
      if ($line -match '^\+\+\+ "') { Stop-QuotedPath $sha }
      if ($line -match '^\+\+\+ b/(.+?)\t?$') { $path = $Matches[1]; [void]$covered.Add("$sha`0$path"); continue }
      if ($line -eq '+++ /dev/null') { continue }
      if ($line.StartsWith('+++ ')) { Stop-Scan "commit:$sha has a diff header the scan cannot read." }
      if ($line -match '^@@ ') { $inHeader = $false } else { continue }
    }
    if ($line -match '^@@ -\S+ \+(\d+)') { $newLine = [int]$Matches[1]; continue }
    if ($line.StartsWith('+')) {
      if (-not $path) { Stop-Scan "commit:$sha has an added line with no file; cannot scan it safely." }
      if (Test-Line $line.Substring(1)) { Add-Hit "commit:$sha $(Format-Path $path)" $newLine }
      $newLine++
    }
  }
  if ($seen.Count -ne $commits.Count) { Stop-Scan 'git log did not list every commit in the range.' }

  foreach ($c in $commits.Keys) {
    $parent = $commits[$c]
    $treeArgs = @('-c', 'diff.relative=false', 'diff-tree', '-r', '--no-renames', '-z')
    $treeArgs += if ($parent) { @($parent, $c) } else { @('--root', '--no-commit-id', $c) }
    Test-RawEntries (Invoke-GitText $treeArgs) "commit:$c " $c $covered
  }
}

# ---------- modes ----------
switch ($Mode) {
  'Staged' {
    $raw = Invoke-GitText @('-c', 'diff.relative=false', 'diff', '--cached', '--raw', '-z', '--no-abbrev', '--no-renames', '--no-ext-diff', '--no-textconv', '--ignore-submodules=none')
    Test-RawEntries $raw '' '' $null
  }
  'CommitMsg' {
    if (-not $MessageFile -or -not (Test-Path -LiteralPath $MessageFile)) { Stop-Scan '-MessageFile is required and must exist.' }
    Test-Content ([System.IO.File]::ReadAllBytes($MessageFile)) (Format-Path $MessageFile) $MessageFile
  }
  'Push' {
    # Ref names come in <local_ref> <remote_ref> pairs. A deletion ("(delete)")
    # publishes nothing, so removing a leaked remote ref is not blocked.
    $refs = @($PushRefs | ForEach-Object { $_ -split '\s+' } | Where-Object { $_ })
    if ($refs.Count % 2 -ne 0) { Stop-Scan '-PushRefs must hold <local_ref> <remote_ref> pairs.' }
    for ($i = 0; $i -lt $refs.Count; $i += 2) {
      if ($refs[$i] -eq '(delete)') { continue }
      Test-PathHit 'ref ' $refs[$i]
      Test-PathHit 'ref ' $refs[$i + 1]
    }
    $ranges = @($PushRanges | ForEach-Object { $_ -split '[,\s]+' } | Where-Object { $_ })
    foreach ($r in $ranges) {
      $remoteSha, $local = $r -split '\.\.', 2
      if ($local -match '^0+$') { continue }   # ref deletion
      if (-not (Test-RefTarget $local)) { continue }   # a blob or tree, scanned whole
      if ($remoteSha -match '^0+$') {
        $exclude = if ($Remote) { "--remotes=$Remote" } else { '--remotes' }
        Test-Log @($local, '--not', $exclude)
      }
      else { Test-Log @("$remoteSha..$local") }
    }
  }
  'Tree' {
    $head = Invoke-GitBytes -GitArgs @('rev-parse', '--verify', '-q', 'HEAD') -AllowFail
    if ($head.Length -gt 0) { Test-TreeEntries 'HEAD' '' }
  }
  'History' {
    # One snapshot of every ref (and HEAD): names are checked, tags, blobs and
    # trees are scanned here, and every tip that reaches a commit is walked.
    $tips = [System.Collections.Generic.List[string]]::new()
    foreach ($l in (Invoke-GitText @('for-each-ref', '--format=%(objectname) %(refname)')) -split $NewlineSplit) {
      if ($l -eq '') { continue }
      if ($l -notmatch '^([0-9a-f]+) (\S+)$') { Stop-Scan 'unexpected for-each-ref output.' }
      $id = $Matches[1]; $name = $Matches[2]
      Test-PathHit 'ref ' $name
      if (Test-RefTarget $id) { $tips.Add($id) }
    }
    $headId = $Utf8.GetString((Invoke-GitBytes -GitArgs @('rev-parse', '--verify', '-q', 'HEAD') -AllowFail)).Trim()
    if ($headId) { $tips.Add($headId) }
    if ($tips.Count -gt 0) { Test-Log @() ((@($tips | Select-Object -Unique) -join "`n") + "`n") }
  }
}
Close-Batch

# ---------- report ----------
if ($AllowedCount -gt 0) { Write-Output "privacy-scan: $AllowedCount allowed line(s) skipped (privacy:allow)." }
if ($Hits.Count -gt 0) {
  $Hits | Select-Object -Unique | ForEach-Object { Write-Output $_ }
  exit 1
}
exit 0

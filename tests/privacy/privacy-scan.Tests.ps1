BeforeAll {
  $script:Scan = Join-Path $PSScriptRoot '..\..\scripts\privacy-scan.ps1' | Resolve-Path -ErrorAction SilentlyContinue
  if (-not $script:Scan) { $script:Scan = Join-Path $PSScriptRoot '..\..\scripts\privacy-scan.ps1' }
  $script:Scan = [string]$script:Scan

  function script:Invoke-TestGit {
    git -c user.name=t -c user.email=t@users.noreply.github.com -c core.autocrlf=false @args 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "git $args failed" }
  }

  function script:New-Repo([string]$Name) {
    $dir = Join-Path $TestDrive $Name
    New-Item -ItemType Directory -Path $dir | Out-Null
    Push-Location $dir
    try { Invoke-TestGit init -q -b main } finally { Pop-Location }
    return $dir
  }

  function script:Write-Patterns([string]$Name, [string[]]$Lines) {
    $p = Join-Path $TestDrive $Name
    Set-Content -LiteralPath $p -Value $Lines -Encoding utf8
    return $p
  }

  # Runs the scan inside $Repo; returns exit code and output lines.
  function script:Invoke-Scan([string]$Repo, [string[]]$ScanArgs) {
    Push-Location $Repo
    try {
      $out = & pwsh -NoProfile -File $script:Scan @ScanArgs 2>&1 | ForEach-Object { "$_" }
      return [pscustomobject]@{ Code = $LASTEXITCODE; Output = @($out) }
    } finally { Pop-Location }
  }

  function script:Commit-All([string]$Repo, [string]$Msg = 'c') {
    Push-Location $Repo
    try { Invoke-TestGit add -A; Invoke-TestGit commit -q -m $Msg } finally { Pop-Location }
  }

  function script:Get-Head([string]$Repo, [string]$Rev = 'HEAD') {
    Push-Location $Repo
    try { return (git rev-parse $Rev).Trim() } finally { Pop-Location }
  }

  function script:Get-PathHash([string]$Path) {
    $h = [System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($Path))
    return [System.Convert]::ToHexString($h).Substring(0, 12).ToLowerInvariant()
  }

  $script:Zero = '0' * 40
  $script:Patterns = Write-Patterns 'patterns.txt' @('# synthetic', '', 'acme\s+widgets', '(?-i)\bZorblax\b')
}

Describe 'privacy-scan' {
  It 'Tree: clean repo exits 0 with no output' {
    $r = New-Repo 'tree-clean'
    Set-Content (Join-Path $r 'a.txt') 'nothing to see'
    Commit-All $r
    $res = Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', $script:Patterns)
    $res.Code | Should -Be 0
    $res.Output | Should -BeNullOrEmpty
  }

  It 'Tree: a match prints path:line and never the matched text' {
    $r = New-Repo 'tree-match'
    Set-Content (Join-Path $r 'a.txt') @('ok', 'I work at Acme Widgets today')
    Commit-All $r
    $res = Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', $script:Patterns)
    $res.Code | Should -Be 1
    $res.Output | Should -Contain 'a.txt:2'
    ($res.Output -join "`n") | Should -Not -Match 'Widgets'
  }

  It 'is case-insensitive by default; (?-i) lines are case-sensitive' {
    $r = New-Repo 'case'
    Set-Content (Join-Path $r 'a.txt') @('ACME   WIDGETS', 'zorblax lower', 'Zorblax proper')
    Commit-All $r
    $res = Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', $script:Patterns)
    $res.Code | Should -Be 1
    $res.Output | Should -Contain 'a.txt:1'
    $res.Output | Should -Not -Contain 'a.txt:2'
    $res.Output | Should -Contain 'a.txt:3'
  }

  It 'Staged: scans the staged blob, not the working copy (partially staged file)' {
    $r = New-Repo 'staged-blob'
    Set-Content (Join-Path $r 'a.txt') 'clean'
    Commit-All $r
    Push-Location $r
    try {
      Set-Content 'a.txt' 'leak Acme Widgets'
      Invoke-TestGit add a.txt
      Set-Content 'a.txt' 'clean again'
    } finally { Pop-Location }
    (Invoke-Scan $r @('-Mode', 'Staged', '-PatternFile', $script:Patterns)).Code | Should -Be 1

    Push-Location $r
    try {
      Set-Content 'a.txt' 'clean staged'
      Invoke-TestGit add a.txt
      Set-Content 'a.txt' 'dirty Acme Widgets in working copy only'
    } finally { Pop-Location }
    (Invoke-Scan $r @('-Mode', 'Staged', '-PatternFile', $script:Patterns)).Code | Should -Be 0
  }

  It 'Staged: a matching file NAME is reported' {
    $r = New-Repo 'staged-name'
    Set-Content (Join-Path $r 'seed.txt') 'x'
    Commit-All $r
    Set-Content (Join-Path $r 'acme widgets notes.txt') 'harmless body'
    Push-Location $r; try { Invoke-TestGit add -A } finally { Pop-Location }
    $res = Invoke-Scan $r @('-Mode', 'Staged', '-PatternFile', $script:Patterns)
    $res.Code | Should -Be 1
    $res.Output | Should -Contain "<path matched> sha256:$(Get-PathHash 'acme widgets notes.txt')"
    ($res.Output -join "`n") | Should -Not -Match '(?i)acme|widgets'
    $shown = Invoke-Scan $r @('-Mode', 'Staged', '-PatternFile', $script:Patterns, '-ShowPaths')
    $shown.Code | Should -Be 1
    ($shown.Output -join "`n") | Should -Match 'acme widgets notes\.txt'
  }

  It 'Staged: deleted files are not scanned; renamed-and-edited files are' {
    $r = New-Repo 'staged-del-ren'
    Set-Content (Join-Path $r 'gone.txt') 'Acme Widgets'
    Set-Content (Join-Path $r 'old.txt') (1..20 | ForEach-Object { "line $_" })
    Commit-All $r
    Push-Location $r
    try {
      Invoke-TestGit rm -q gone.txt
      Invoke-TestGit add -A
    } finally { Pop-Location }
    (Invoke-Scan $r @('-Mode', 'Staged', '-PatternFile', $script:Patterns)).Code | Should -Be 0

    Push-Location $r
    try {
      Invoke-TestGit mv old.txt new.txt
      Add-Content new.txt 'Zorblax sneaked in'
      Invoke-TestGit add -A
    } finally { Pop-Location }
    $res = Invoke-Scan $r @('-Mode', 'Staged', '-PatternFile', $script:Patterns)
    $res.Code | Should -Be 1
    $res.Output | Should -Contain 'new.txt:21'
  }

  It 'CommitMsg: a match in the message exits 1' {
    $r = New-Repo 'msg'
    $f = Join-Path $TestDrive 'msg.txt'
    Set-Content $f 'feat: talk to acme widgets'
    (Invoke-Scan $r @('-Mode', 'CommitMsg', '-MessageFile', $f, '-PatternFile', $script:Patterns)).Code | Should -Be 1
    Set-Content $f 'feat: nothing here'
    (Invoke-Scan $r @('-Mode', 'CommitMsg', '-MessageFile', $f, '-PatternFile', $script:Patterns)).Code | Should -Be 0
  }

  It 'Push: a line added in commit 1 and removed in commit 2 of the same push is caught' {
    $r = New-Repo 'push-add-remove'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    Push-Location $r
    try { $base = (git rev-parse HEAD).Trim() } finally { Pop-Location }
    Set-Content (Join-Path $r 'a.txt') @('base', 'Acme Widgets')
    Commit-All $r 'leak'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'cleanup'
    Push-Location $r
    try { $head = (git rev-parse HEAD).Trim() } finally { Pop-Location }
    $res = Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$base..$head", '-PatternFile', $script:Patterns)
    $res.Code | Should -Be 1
    ($res.Output -join "`n") | Should -Match 'commit:[0-9a-f]{40} a\.txt:2'
    ($res.Output -join "`n") | Should -Not -Match 'Widgets'
  }

  It 'Push: new branch (all-zero remote sha) scans its unpushed commits' {
    $r = New-Repo 'push-new'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    Set-Content (Join-Path $r 'b.txt') 'Zorblax'
    Commit-All $r 'leak'
    Push-Location $r
    try { $head = (git rev-parse HEAD).Trim() } finally { Pop-Location }
    $zero = '0' * 40
    $res = Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$zero..$head", '-PatternFile', $script:Patterns)
    $res.Code | Should -Be 1
    ($res.Output -join "`n") | Should -Match 'b\.txt:1'
    # a ref deletion is skipped
    (Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$head..$zero", '-PatternFile', $script:Patterns)).Code | Should -Be 0
  }

  It 'UTF-16 LE file with BOM is decoded and scanned' {
    $r = New-Repo 'utf16'
    $bytes = [System.Text.Encoding]::Unicode.GetPreamble() + [System.Text.Encoding]::Unicode.GetBytes("fine`r`nacme widgets here`r`n")
    [System.IO.File]::WriteAllBytes((Join-Path $r 'u.txt'), $bytes)
    Commit-All $r
    $res = Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', $script:Patterns)
    $res.Code | Should -Be 1
    $res.Output | Should -Contain 'u.txt:2'
  }

  It 'UTF-32 LE file with BOM is decoded as UTF-32 (not mistaken for UTF-16) and scanned' {
    $r = New-Repo 'utf32'
    $enc = [System.Text.UTF32Encoding]::new($false, $true)
    $bytes = $enc.GetPreamble() + $enc.GetBytes("fine`r`nacme widgets here`r`n")
    $bytes[0..3] | Should -Be @(0xFF, 0xFE, 0x00, 0x00)
    [System.IO.File]::WriteAllBytes((Join-Path $r 'u32.txt'), $bytes)
    Commit-All $r
    $res = Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', $script:Patterns)
    $res.Code | Should -Be 1
    $res.Output | Should -Contain 'u32.txt:2'
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    ($h.Output -join "`n") | Should -Match 'u32\.txt:2'
  }

  It 'unknown binary (.docx) fails; allowed binary (.png) is skipped' {
    $r = New-Repo 'binary'
    $bin = [byte[]](0x50, 0x4B, 0, 0, 1, 2, 3)
    [System.IO.File]::WriteAllBytes((Join-Path $r 'pic.png'), $bin)
    Commit-All $r
    (Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', $script:Patterns)).Code | Should -Be 0
    [System.IO.File]::WriteAllBytes((Join-Path $r 'doc.docx'), $bin)
    Commit-All $r
    $res = Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', $script:Patterns)
    $res.Code | Should -Be 1
    ($res.Output -join "`n") | Should -Match 'doc\.docx'
  }

  It 'privacy:allow on a line suppresses that line only' {
    $r = New-Repo 'allow'
    Set-Content (Join-Path $r 'a.txt') @('Acme Widgets privacy:allow', 'Acme Widgets')
    Commit-All $r
    $res = Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', $script:Patterns)
    $res.Code | Should -Be 1
    $res.Output | Should -Contain 'a.txt:2'
    $res.Output | Should -Not -Contain 'a.txt:1'
    ($res.Output -join "`n") | Should -Match '1 allowed'
  }

  It 'missing pattern file and no env patterns exits 2 with a message' {
    $r = New-Repo 'nopat'
    Set-Content (Join-Path $r 'a.txt') 'x'
    Commit-All $r
    $res = Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', (Join-Path $TestDrive 'does-not-exist.txt'))
    $res.Code | Should -Be 2
    ($res.Output -join '') | Should -Match 'pattern'
  }

  It 'pattern file with only comments exits 2' {
    $r = New-Repo 'comments'
    Set-Content (Join-Path $r 'a.txt') 'x'
    Commit-All $r
    $p = Write-Patterns 'only-comments.txt' @('# nothing', '', '   ')
    (Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', $p)).Code | Should -Be 2
  }

  It 'PatternsFromEnv reads newline-separated patterns' {
    $r = New-Repo 'env'
    Set-Content (Join-Path $r 'a.txt') @('fine', 'Zorblax')
    Commit-All $r
    $old = $env:JR_TEST_PATTERNS
    try {
      $env:JR_TEST_PATTERNS = "# c`nacme\s+widgets`n(?-i)\bZorblax\b`n"
      $res = Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', (Join-Path $TestDrive 'nope.txt'), '-PatternsFromEnv', 'JR_TEST_PATTERNS')
      $res.Code | Should -Be 1
      $res.Output | Should -Contain 'a.txt:2'
    } finally { $env:JR_TEST_PATTERNS = $old }
  }

  It 'History: added lines across all history are caught even after removal' {
    $r = New-Repo 'history'
    Set-Content (Join-Path $r 'a.txt') 'Acme Widgets'
    Commit-All $r 'leak'
    Set-Content (Join-Path $r 'a.txt') 'clean'
    Commit-All $r 'fix'
    (Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', $script:Patterns)).Code | Should -Be 0
    (Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)).Code | Should -Be 1
  }
  It 'History: an added line starting with "++ " is scanned (not mistaken for a diff header)' {
    $r = script:New-Repo 'plusplus'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    Set-Content (Join-Path $r 'a.txt') @('base', '++ acme widgets', '++ b/x')
    Commit-All $r 'leak'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'cleanup'
    $res = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $res.Code | Should -Be 1
    ($res.Output -join "`n") | Should -Match 'a\.txt:2'
  }

  It 'History and Push: a match in a commit message is caught, reported as message:<n>' {
    $r = script:New-Repo 'commit-message'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    Push-Location $r; try { $base = (git rev-parse HEAD).Trim() } finally { Pop-Location }
    Set-Content (Join-Path $r 'a.txt') 'more'
    Commit-All $r "subject`n`nbody mentions Acme Widgets"
    Push-Location $r; try { $head = (git rev-parse HEAD).Trim() } finally { Pop-Location }
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    ($h.Output -join "`n") | Should -Match "commit:$head message:3"
    ($h.Output -join "`n") | Should -Not -Match 'Widgets'
    (Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$base..$head", '-PatternFile', $script:Patterns)).Code | Should -Be 1
  }

  It 'History and Push: a match in author email is caught, reported as author' {
    $r = script:New-Repo 'author'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    Push-Location $r; try { $base = (git rev-parse HEAD).Trim() } finally { Pop-Location }
    Set-Content (Join-Path $r 'a.txt') 'more'
    Push-Location $r
    try { Invoke-TestGit add -A; Invoke-TestGit commit -q -m clean --author 'Someone <Zorblax@example.com>' } finally { Pop-Location }
    Push-Location $r; try { $head = (git rev-parse HEAD).Trim() } finally { Pop-Location }
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    ($h.Output -join "`n") | Should -Match "commit:$head author"
    ($h.Output -join "`n") | Should -Not -Match 'Zorblax'
    (Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$base..$head", '-PatternFile', $script:Patterns)).Code | Should -Be 1
  }

  It 'History and Push: a non-ASCII file name is scanned correctly (paths printed plainly, not quoted)' {
    $r = script:New-Repo 'nonascii'
    Set-Content (Join-Path $r 'seed.txt') 'base'
    Commit-All $r 'base'
    Push-Location $r; try { $base = (git rev-parse HEAD).Trim() } finally { Pop-Location }
    Set-Content -LiteralPath (Join-Path $r "caf$([char]0xE9).txt") 'Acme Widgets'
    Commit-All $r 'add'
    Push-Location $r; try { $head = (git rev-parse HEAD).Trim() } finally { Pop-Location }
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    ($h.Output -join "`n") | Should -Match 'caf.+\.txt:1'
    (Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$base..$head", '-PatternFile', $script:Patterns)).Code | Should -Be 1
  }

  It 'History: a non-ASCII-named UTF-16 file (binary fallback) is fetched and scanned' {
    $r = script:New-Repo 'nonascii-utf16'
    $bytes = [System.Text.Encoding]::Unicode.GetPreamble() + [System.Text.Encoding]::Unicode.GetBytes("x`r`nacme widgets`r`n")
    [System.IO.File]::WriteAllBytes((Join-Path $r "caf$([char]0xE9).txt"), $bytes)
    Commit-All $r 'add'
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    ($h.Output -join "`n") | Should -Match 'caf.+\.txt:2'
  }

  It 'History and Push: a leak introduced only in a merge resolution is caught' {
    $r = script:New-Repo 'evil-merge'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    Push-Location $r
    try {
      $base = (git rev-parse HEAD).Trim()
      Invoke-TestGit checkout -q -b side
      Set-Content 'side.txt' 'side work'
      Invoke-TestGit add -A; Invoke-TestGit commit -q -m side
      Invoke-TestGit checkout -q main
      Set-Content 'main.txt' 'main work'
      Invoke-TestGit add -A; Invoke-TestGit commit -q -m main
      Invoke-TestGit merge -q --no-ff --no-commit side
      # The leak exists in neither parent: only the merge commit introduces it.
      Set-Content 'a.txt' @('base', 'Acme Widgets')
      Invoke-TestGit add -A; Invoke-TestGit commit -q -m 'merge side'
      $merge = (git rev-parse HEAD).Trim()
    } finally { Pop-Location }
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    ($h.Output -join "`n") | Should -Match "commit:$merge a\.txt:2"
    ($h.Output -join "`n") | Should -Not -Match 'Widgets'
    $p = Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$base..$merge", '-PatternFile', $script:Patterns)
    $p.Code | Should -Be 1
    ($p.Output -join "`n") | Should -Match "commit:$merge a\.txt:2"
  }

  It 'History and Push: an unknown binary (.docx) holding a match fails, with and without a textconv driver' {
    foreach ($withTextconv in $false, $true) {
      $r = script:New-Repo "docx-$withTextconv"
      Set-Content (Join-Path $r 'seed.txt') 'base'
      if ($withTextconv) {
        # A textconv driver hides the bytes from `git log -p` (Git for Windows ships one for .docx).
        Set-Content (Join-Path $r '.gitattributes') '*.docx diff=fake'
        Push-Location $r; try { Invoke-TestGit config diff.fake.textconv 'echo clean' } finally { Pop-Location }
      }
      Commit-All $r 'base'
      $base = Get-Head $r
      $bytes = [byte[]](0x50, 0x4B, 3, 4, 0, 0) + [System.Text.Encoding]::ASCII.GetBytes('Acme Widgets') + [byte[]](0, 1, 2)
      [System.IO.File]::WriteAllBytes((Join-Path $r 'doc.docx'), $bytes)
      Commit-All $r 'add doc'
      $head = Get-Head $r
      $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
      $h.Code | Should -Be 1 -Because "textconv=$withTextconv"
      ($h.Output -join "`n") | Should -Match "commit:$head doc\.docx:binary-not-allowed"
      $p = Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$base..$head", '-PatternFile', $script:Patterns)
      $p.Code | Should -Be 1 -Because "textconv=$withTextconv"
    }
  }

  It 'History and Push: a text file marked -diff in .gitattributes is scanned from its blob' {
    $r = script:New-Repo 'minus-diff'
    Set-Content (Join-Path $r '.gitattributes') '*.txt -diff'
    Commit-All $r 'base'
    $base = Get-Head $r
    Set-Content (Join-Path $r 'a.txt') @('fine', 'Acme Widgets')
    Commit-All $r 'add'
    $head = Get-Head $r
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    ($h.Output -join "`n") | Should -Match "commit:$head a\.txt:2"
    (Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$base..$head", '-PatternFile', $script:Patterns)).Code | Should -Be 1
  }

  It 'History and Push: diff.noprefix=true in the repo config does not hide added lines' {
    $r = script:New-Repo 'noprefix'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    $base = Get-Head $r
    Push-Location $r; try { Invoke-TestGit config diff.noprefix true } finally { Pop-Location }
    Set-Content (Join-Path $r 'a.txt') @('base', 'Acme Widgets')
    Commit-All $r 'leak'
    $head = Get-Head $r
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    ($h.Output -join "`n") | Should -Match "commit:$head a\.txt:2"
    (Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$base..$head", '-PatternFile', $script:Patterns)).Code | Should -Be 1
  }

  It 'History and Push: log.showRoot=false in the repo config does not hide the root commit' {
    $r = script:New-Repo 'showroot'
    Push-Location $r; try { Invoke-TestGit config log.showRoot false } finally { Pop-Location }
    Set-Content (Join-Path $r 'a.txt') @('fine', 'Acme Widgets')
    Commit-All $r 'root'
    $head = Get-Head $r
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    ($h.Output -join "`n") | Should -Match "commit:$head a\.txt:2"
    (Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$script:Zero..$head", '-PatternFile', $script:Patterns)).Code | Should -Be 1
  }

  It 'History and Push: the path of an empty file is checked, and History still fails after it is deleted' {
    $r = script:New-Repo 'empty-file'
    Set-Content (Join-Path $r 'seed.txt') 'base'
    Commit-All $r 'base'
    $base = Get-Head $r
    New-Item -ItemType Directory (Join-Path $r 'acme widgets') | Out-Null
    New-Item -ItemType File (Join-Path $r 'acme widgets/.gitkeep') | Out-Null
    Commit-All $r 'add dir'
    $head = Get-Head $r
    $expected = "commit:$head <path matched> sha256:$(Get-PathHash 'acme widgets/.gitkeep')"
    $p = Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$base..$head", '-PatternFile', $script:Patterns)
    $p.Code | Should -Be 1
    $p.Output | Should -Contain $expected
    ($p.Output -join "`n") | Should -Not -Match '(?i)acme|widgets'
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    $h.Output | Should -Contain $expected

    Push-Location $r; try { Invoke-TestGit rm -q -r 'acme widgets'; Invoke-TestGit commit -q -m 'remove dir' } finally { Pop-Location }
    (Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', $script:Patterns)).Code | Should -Be 0
    $h2 = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h2.Code | Should -Be 1
    $h2.Output | Should -Contain $expected
  }

  It 'path match: content hits in a matching path do not print the path; -ShowPaths prints it' {
    $r = script:New-Repo 'path-hash'
    New-Item -ItemType Directory (Join-Path $r 'acme widgets') | Out-Null
    Set-Content (Join-Path $r 'acme widgets/n.txt') @('fine', 'Zorblax')
    Commit-All $r
    $hash = Get-PathHash 'acme widgets/n.txt'
    $t = Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', $script:Patterns)
    $t.Code | Should -Be 1
    $t.Output | Should -Contain "<path matched> sha256:$hash"
    $t.Output | Should -Contain "<path matched> sha256:${hash}:2"
    ($t.Output -join "`n") | Should -Not -Match '(?i)acme|widgets'
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    ($h.Output -join "`n") | Should -Not -Match '(?i)acme|widgets'
    $s = Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', $script:Patterns, '-ShowPaths')
    $s.Code | Should -Be 1
    $s.Output | Should -Contain 'acme widgets/n.txt:2'
  }

  It 'Push and History: a branch name that matches fails' {
    $r = script:New-Repo 'ref-branch'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    $head = Get-Head $r
    $ref = 'refs/heads/prep/Zorblax-interview'
    $p = Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$script:Zero..$head", '-PushRefs', "$ref $ref", '-Remote', 'origin', '-PatternFile', $script:Patterns)
    $p.Code | Should -Be 1
    $p.Output | Should -Contain "ref <path matched> sha256:$(Get-PathHash $ref)"
    ($p.Output -join "`n") | Should -Not -Match 'Zorblax'
    (Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)).Code | Should -Be 0
    Push-Location $r; try { Invoke-TestGit branch 'prep/Zorblax-interview' } finally { Pop-Location }
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    $h.Output | Should -Contain "ref <path matched> sha256:$(Get-PathHash $ref)"
  }

  It 'Push and History: an annotated tag whose message matches fails' {
    $r = script:New-Repo 'ref-annotated'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    $head = Get-Head $r
    Push-Location $r; try { Invoke-TestGit tag -a v1 -m "release`n`nnotes for Acme Widgets onsite" } finally { Pop-Location }
    $tag = Get-Head $r 'refs/tags/v1'
    $tag | Should -Not -Be $head
    # The commit is already on the remote; only the tag object is new.
    Push-Location $r; try { Invoke-TestGit update-ref refs/remotes/origin/main $head } finally { Pop-Location }
    $p = Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$script:Zero..$tag", '-PushRefs', 'refs/tags/v1 refs/tags/v1', '-Remote', 'origin', '-PatternFile', $script:Patterns)
    $p.Code | Should -Be 1
    $p.Output | Should -Contain "tag:$tag message:3"
    ($p.Output -join "`n") | Should -Not -Match 'Widgets'
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    $h.Output | Should -Contain "tag:$tag message:3"
  }

  It 'Push and History: an annotated tag whose tagger matches fails' {
    $r = script:New-Repo 'ref-tagger'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    Push-Location $r
    try {
      git -c user.name=Zorblax -c user.email=z@example.com tag -a v1 -m 'release' 2>&1 | Out-Null
      $LASTEXITCODE | Should -Be 0
    } finally { Pop-Location }
    $tag = Get-Head $r 'refs/tags/v1'
    $p = Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$script:Zero..$tag", '-PushRefs', 'refs/tags/v1 refs/tags/v1', '-PatternFile', $script:Patterns)
    $p.Code | Should -Be 1
    $p.Output | Should -Contain "tag:$tag tagger"
    (Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)).Output | Should -Contain "tag:$tag tagger"
  }

  It 'Push and History: a lightweight tag whose name matches fails' {
    $r = script:New-Repo 'ref-lightweight'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    $head = Get-Head $r
    Push-Location $r; try { Invoke-TestGit tag 'Zorblax-lightweight' } finally { Pop-Location }
    $ref = 'refs/tags/Zorblax-lightweight'
    $p = Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$script:Zero..$head", '-PushRefs', "$ref $ref", '-PatternFile', $script:Patterns)
    $p.Code | Should -Be 1
    $p.Output | Should -Contain "ref <path matched> sha256:$(Get-PathHash $ref)"
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    $h.Output | Should -Contain "ref <path matched> sha256:$(Get-PathHash $ref)"
  }

  It 'Push and History: clean branches and annotated tags pass' {
    $r = script:New-Repo 'ref-clean'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    Push-Location $r; try { Invoke-TestGit branch feature/x; Invoke-TestGit tag -a v1 -m 'release one' } finally { Pop-Location }
    $tag = Get-Head $r 'refs/tags/v1'
    (Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)).Code | Should -Be 0
    $p = Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$script:Zero..$tag", '-PushRefs', 'refs/tags/v1 refs/tags/v1', '-Remote', 'origin', '-PatternFile', $script:Patterns)
    $p.Code | Should -Be 0
    $p.Output | Should -BeNullOrEmpty
  }

  It 'Tree: a gitlink (submodule) path that matches fails' {
    $r = script:New-Repo 'gitlink'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    $head = Get-Head $r
    Push-Location $r
    try { Invoke-TestGit update-index --add --cacheinfo "$([Convert]::ToString(0xE000, 8)),$head,acme widgets sub"; Invoke-TestGit commit -q -m 'gitlink' } finally { Pop-Location }
    $t = Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', $script:Patterns)
    $t.Code | Should -Be 1
    $t.Output | Should -Contain "<path matched> sha256:$(Get-PathHash 'acme widgets sub')"
    (Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)).Code | Should -Be 1
  }

  It 'Push: a new branch to origin scans commits that exist only on another remote' {
    $r = script:New-Repo 'other-remote'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    $base = Get-Head $r
    Set-Content (Join-Path $r 'b.txt') 'Zorblax'
    Commit-All $r 'leak'
    $head = Get-Head $r
    Push-Location $r
    try { Invoke-TestGit update-ref refs/remotes/other/main $head; Invoke-TestGit update-ref refs/remotes/origin/main $base } finally { Pop-Location }
    $p = Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$script:Zero..$head", '-PushRefs', 'refs/heads/main refs/heads/topic', '-Remote', 'origin', '-PatternFile', $script:Patterns)
    $p.Code | Should -Be 1
    ($p.Output -join "`n") | Should -Match "commit:$head b\.txt:1"
    # Commits already on the remote being pushed to are not rescanned.
    Push-Location $r; try { Invoke-TestGit update-ref refs/remotes/origin/main $head } finally { Pop-Location }
    (Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$script:Zero..$head", '-PushRefs', 'refs/heads/main refs/heads/topic', '-Remote', 'origin', '-PatternFile', $script:Patterns)).Code | Should -Be 0
  }

  It 'pre-push hook passes the remote name, ref names and ranges to the scan' {
    $sh = (Get-Command sh -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    if (-not $sh) {
      $gitDir = Split-Path (Split-Path (Split-Path (git --exec-path)))
      $candidate = Join-Path $gitDir 'usr\bin\sh.exe'
      if (Test-Path $candidate) { $sh = $candidate }
    }
    if (-not $sh) { Set-ItResult -Skipped -Because 'no POSIX sh found'; return }
    $hook = [string](Resolve-Path (Join-Path $PSScriptRoot '..\..\.githooks\pre-push'))
    $fake = Join-Path $TestDrive 'fakebin'
    New-Item -ItemType Directory $fake | Out-Null
    # A stand-in pwsh that prints each argument on its own line.
    [System.IO.File]::WriteAllText((Join-Path $fake 'pwsh'), "#!/bin/sh`nfor a in `"`$@`"; do printf '%s\n' `"`$a`"; done`n")
    $a = '1' * 40; $b = '2' * 40
    $psi = [System.Diagnostics.ProcessStartInfo]::new($sh)
    foreach ($x in $hook, 'origin', 'https://example.invalid/r.git') { $psi.ArgumentList.Add($x) }
    $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.UseShellExecute = $false
    $psi.Environment['PATH'] = "$fake;$env:PATH"
    $proc = [System.Diagnostics.Process]::Start($psi)
    $proc.StandardInput.Write("refs/heads/main $a refs/heads/main $b`nrefs/tags/v1 $b refs/tags/v1 $script:Zero`n")
    $proc.StandardInput.Close()
    $out = @($proc.StandardOutput.ReadToEnd() -split "`n" | Where-Object { $_ -ne '' })
    $proc.WaitForExit()
    $proc.ExitCode | Should -Be 0
    $out | Should -Be @(
      '-NoProfile', '-File', 'scripts/privacy-scan.ps1', '-Mode', 'Push', '-Remote', 'origin',
      '-PushRanges', "$b..$a,$script:Zero..$b",
      '-PushRefs', 'refs/heads/main refs/heads/main refs/tags/v1 refs/tags/v1')
  }

  Context 'refs that point at blobs and trees' {
    BeforeEach {
      $script:R = script:New-Repo "nonc-$([guid]::NewGuid().ToString('N').Substring(0, 6))"
      Set-Content (Join-Path $script:R 'a.txt') 'base'
      Commit-All $script:R 'base'
      $script:Base = Get-Head $script:R
      $leak = Join-Path $TestDrive "leak-$([guid]::NewGuid().ToString('N').Substring(0, 6)).txt"
      Set-Content -LiteralPath $leak @('fine', 'Acme Widgets')
      Push-Location $script:R
      try {
        $script:Blob = (git hash-object -w $leak).Trim()
        # A tree holding that blob, built in a scratch index so no commit reaches it.
        $old = $env:GIT_INDEX_FILE
        try {
          $env:GIT_INDEX_FILE = Join-Path $TestDrive "idx-$([guid]::NewGuid().ToString('N'))"
          Invoke-TestGit update-index --add --cacheinfo "100644,$script:Blob,x.txt"
          $script:Tree = (git write-tree).Trim()
        } finally { $env:GIT_INDEX_FILE = $old }
      } finally { Pop-Location }
    }

    It 'Push and History: a lightweight tag to a blob scans the blob' {
      Push-Location $script:R; try { Invoke-TestGit tag blobtag $script:Blob } finally { Pop-Location }
      $p = Invoke-Scan $script:R @('-Mode', 'Push', '-PushRanges', "$script:Zero..$script:Blob", '-PushRefs', 'refs/tags/blobtag refs/tags/blobtag', '-Remote', 'origin', '-PatternFile', $script:Patterns)
      $p.Code | Should -Be 1
      $p.Output | Should -Contain "object:$($script:Blob):2"
      $p2 = Invoke-Scan $script:R @('-Mode', 'Push', '-PushRanges', "$script:Base..$script:Blob", '-PatternFile', $script:Patterns)
      $p2.Code | Should -Be 1
      $h = Invoke-Scan $script:R @('-Mode', 'History', '-PatternFile', $script:Patterns)
      $h.Code | Should -Be 1
      $h.Output | Should -Contain "object:$($script:Blob):2"
    }

    It 'Push and History: a lightweight tag to a tree scans every path and blob in it' {
      Push-Location $script:R; try { Invoke-TestGit tag treetag $script:Tree } finally { Pop-Location }
      $p = Invoke-Scan $script:R @('-Mode', 'Push', '-PushRanges', "$script:Zero..$script:Tree", '-PushRefs', 'refs/tags/treetag refs/tags/treetag', '-Remote', 'origin', '-PatternFile', $script:Patterns)
      $p.Code | Should -Be 1
      $p.Output | Should -Contain "object:$script:Tree x.txt:2"
      $h = Invoke-Scan $script:R @('-Mode', 'History', '-PatternFile', $script:Patterns)
      $h.Code | Should -Be 1
      $h.Output | Should -Contain "object:$script:Tree x.txt:2"
    }

    It 'Push and History: an annotated tag that peels to a blob scans the blob' {
      Push-Location $script:R; try { Invoke-TestGit tag -a -m 'clean msg' atag $script:Blob } finally { Pop-Location }
      $tag = Get-Head $script:R 'refs/tags/atag'
      $p = Invoke-Scan $script:R @('-Mode', 'Push', '-PushRanges', "$script:Zero..$tag", '-PushRefs', 'refs/tags/atag refs/tags/atag', '-Remote', 'origin', '-PatternFile', $script:Patterns)
      $p.Code | Should -Be 1
      $p.Output | Should -Contain "object:$($script:Blob):2"
      (Invoke-Scan $script:R @('-Mode', 'History', '-PatternFile', $script:Patterns)).Code | Should -Be 1
    }
  }

  It 'History and Push: a raw 0x02 in a commit message does not end message scanning' {
    $r = script:New-Repo 'msg-ctrl'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    $base = Get-Head $r
    Set-Content (Join-Path $r 'a.txt') 'more'
    $msg = Join-Path $TestDrive 'msg-ctrl.txt'
    [System.IO.File]::WriteAllText($msg, "subject`n`nbody $([char]2)`nAcme Widgets here`n")
    Push-Location $r; try { Invoke-TestGit add -A; Invoke-TestGit commit -q -F $msg } finally { Pop-Location }
    $head = Get-Head $r
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    $h.Output | Should -Contain "commit:$head message:4"
    (Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$base..$head", '-PatternFile', $script:Patterns)).Code | Should -Be 1
  }

  It 'History and Push: fake diff lines in a commit message cannot downgrade a -diff file scan' {
    $r = script:New-Repo 'msg-fake-diff'
    Set-Content (Join-Path $r '.gitattributes') 'secret.txt -diff'
    Commit-All $r 'base'
    $base = Get-Head $r
    Set-Content (Join-Path $r 'secret.txt') 'Acme Widgets'
    $msg = Join-Path $TestDrive 'msg-fake.txt'
    [System.IO.File]::WriteAllText($msg, "add`n`n$([char]2)`ndiff --git a/secret.txt b/secret.txt`n+++ b/secret.txt`n")
    Push-Location $r; try { Invoke-TestGit add -A; Invoke-TestGit commit -q -F $msg } finally { Pop-Location }
    $head = Get-Head $r
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    $h.Output | Should -Contain "commit:$head secret.txt:1"
    $p = Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$base..$head", '-PatternFile', $script:Patterns)
    $p.Code | Should -Be 1
    $p.Output | Should -Contain "commit:$head secret.txt:1"
  }

  It 'History: a match in an extra commit header (mergetag) is caught' {
    $r = script:New-Repo 'extra-header'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    Push-Location $r
    try {
      $tree = (git rev-parse 'HEAD^{tree}').Trim()
      $raw = "tree $tree`nauthor t <t@x> 1700000000 +0000`ncommitter t <t@x> 1700000000 +0000`nmergetag object $tree`n type tree`n tag v0`n `n notes on Zorblax`n`nclean message`n"
      $f = Join-Path $TestDrive 'raw-commit.txt'
      [System.IO.File]::WriteAllText($f, $raw)
      $c = (git hash-object -t commit -w $f).Trim()
      Invoke-TestGit update-ref refs/heads/main $c
    } finally { Pop-Location }
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 1
    $h.Output | Should -Contain "commit:$c header"
    ($h.Output -join "`n") | Should -Not -Match 'Zorblax'
  }

  It 'History: a commit with an ISO-8859-1 encoding header is decoded with it (message and author)' {
    $r = script:New-Repo 'latin1-commit'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    $word = "m$([char]0xFC)llerzz"
    $pat = Write-Patterns 'latin1-patterns.txt' @($word)
    Push-Location $r
    try {
      $tree = (git rev-parse 'HEAD^{tree}').Trim()
      $raw = "tree $tree`nauthor $word <t@x> 1700000000 +0000`ncommitter t <t@x> 1700000000 +0000`nencoding ISO-8859-1`n`nsubject about $word`n"
      $f = Join-Path $TestDrive 'latin1-commit.txt'
      [System.IO.File]::WriteAllBytes($f, [System.Text.Encoding]::Latin1.GetBytes($raw))
      $c = (git hash-object -t commit -w $f).Trim()
      Invoke-TestGit update-ref refs/heads/main $c
    } finally { Pop-Location }
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $pat)
    $h.Code | Should -Be 1
    $h.Output | Should -Contain "commit:$c author"
    $h.Output | Should -Contain "commit:$c message:1"
    ($h.Output -join "`n") | Should -Not -Match 'llerzz'
  }

  It 'History: a commit whose encoding header .NET does not know exits 2' {
    $r = script:New-Repo 'unknown-encoding'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    Push-Location $r
    try {
      $tree = (git rev-parse 'HEAD^{tree}').Trim()
      $raw = "tree $tree`nauthor t <t@x> 1700000000 +0000`ncommitter t <t@x> 1700000000 +0000`nencoding x-no-such-charset-zz`n`nclean message`n"
      $f = Join-Path $TestDrive 'unknown-encoding.txt'
      [System.IO.File]::WriteAllText($f, $raw)
      $c = (git hash-object -t commit -w $f).Trim()
      Invoke-TestGit update-ref refs/heads/main $c
    } finally { Pop-Location }
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)
    $h.Code | Should -Be 2
    ($h.Output -join "`n") | Should -Match "commit:$c"
  }

  It 'History: a commit with an explicit UTF-8 encoding header is scanned as UTF-8' {
    $r = script:New-Repo 'utf8-header'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    $word = "m$([char]0xFC)llerzz"
    $pat = Write-Patterns 'utf8-header-patterns.txt' @($word)
    Push-Location $r
    try {
      $tree = (git rev-parse 'HEAD^{tree}').Trim()
      $raw = "tree $tree`nauthor t <t@x> 1700000000 +0000`ncommitter t <t@x> 1700000000 +0000`nencoding utf-8`n`nsubject about $word`n"
      $f = Join-Path $TestDrive 'utf8-header.txt'
      [System.IO.File]::WriteAllBytes($f, [System.Text.UTF8Encoding]::new($false).GetBytes($raw))
      $c = (git hash-object -t commit -w $f).Trim()
      Invoke-TestGit update-ref refs/heads/main $c
    } finally { Pop-Location }
    $h = Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $pat)
    $h.Code | Should -Be 1
    $h.Output | Should -Contain "commit:$c message:1"
  }

  It 'History and Push: a replacement ref does not hide the commit that is really pushed' {
    $r = script:New-Repo 'replace'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    Push-Location $r
    try {
      Invoke-TestGit checkout -q -b clean
      Set-Content 'b.txt' 'clean'
      Invoke-TestGit add -A; Invoke-TestGit commit -q -m clean
      $clean = (git rev-parse HEAD).Trim()
      Invoke-TestGit checkout -q main
      Set-Content 'b.txt' 'Acme Widgets'
      Invoke-TestGit add -A; Invoke-TestGit commit -q -m leak
      $leak = (git rev-parse HEAD).Trim()
      Invoke-TestGit branch -q -D clean
      Invoke-TestGit replace $leak $clean
    } finally { Pop-Location }
    (Invoke-Scan $r @('-Mode', 'History', '-PatternFile', $script:Patterns)).Code | Should -Be 1
    $p = Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$script:Zero..$leak", '-Remote', 'origin', '-PatternFile', $script:Patterns)
    $p.Code | Should -Be 1
    ($p.Output -join "`n") | Should -Match "commit:$leak b\.txt:1"
  }

  It 'Staged: a gitlink path is checked even when diff.ignoreSubmodules=all' {
    $r = script:New-Repo 'staged-gitlink'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    $head = Get-Head $r
    Push-Location $r
    try {
      Invoke-TestGit config diff.ignoreSubmodules all
      Invoke-TestGit update-index --add --cacheinfo "$([Convert]::ToString(0xE000, 8)),$head,acme widgets sub"
    } finally { Pop-Location }
    $s = Invoke-Scan $r @('-Mode', 'Staged', '-PatternFile', $script:Patterns)
    $s.Code | Should -Be 1
    $s.Output | Should -Contain "<path matched> sha256:$(Get-PathHash 'acme widgets sub')"
  }

  It 'Push: deleting a remote ref whose name matches is allowed (cleanup)' {
    $r = script:New-Repo 'delete-ref'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    $head = Get-Head $r
    $res = Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$head..$script:Zero", '-PushRefs', '(delete) refs/heads/prep/Zorblax-interview', '-Remote', 'origin', '-PatternFile', $script:Patterns)
    $res.Code | Should -Be 0
    # a non-deleting push of the same name still fails
    (Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$script:Zero..$head", '-PushRefs', 'refs/heads/main refs/heads/prep/Zorblax-interview', '-Remote', 'origin', '-PatternFile', $script:Patterns)).Code | Should -Be 1
  }

  It 'Push: an odd number of ref names cannot be paired and exits 2' {
    $r = script:New-Repo 'odd-refs'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    $head = Get-Head $r
    (Invoke-Scan $r @('-Mode', 'Push', '-PushRanges', "$script:Zero..$head", '-PushRefs', 'refs/heads/main', '-PatternFile', $script:Patterns)).Code | Should -Be 2
  }

  It 'Tree: a path containing a newline is not skipped' {
    $r = script:New-Repo 'newline-path'
    Set-Content (Join-Path $r 'a.txt') 'base'
    Commit-All $r 'base'
    $leak = Join-Path $TestDrive 'nl-leak.txt'
    Set-Content -LiteralPath $leak 'Acme Widgets'
    Push-Location $r
    try {
      $b = (git hash-object -w $leak).Trim()
      Invoke-TestGit -c core.protectNTFS=false update-index --add --cacheinfo "100644,$b,odd`nname.txt"
      Invoke-TestGit commit -q -m odd
    } finally { Pop-Location }
    (Invoke-Scan $r @('-Mode', 'Tree', '-PatternFile', $script:Patterns)).Code | Should -Be 1
  }
}

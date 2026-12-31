BeforeAll {
  $script:Root = [string](Resolve-Path (Join-Path $PSScriptRoot '..\..'))
  $script:ScanPath = Join-Path $script:Root 'scripts\privacy-scan.ps1'

  # Reads the steps of one job in ci.yml into objects (name, uses, shell,
  # with, env, run). A small structured reader for this file's layout: a step
  # starts at "      - ", its keys sit at 8 spaces, map entries and block
  # scalar lines at 10 or more. Any other shape fails the parse.
  function script:Get-CiSteps([string]$Job) {
    $lines = [System.IO.File]::ReadAllLines((Join-Path $script:Root '.github\workflows\ci.yml'))
    $jobLine = [Array]::IndexOf($lines, "  ${Job}:")
    if ($jobLine -lt 0) { throw "ci.yml: jobs.$Job not found" }
    $start = [Array]::IndexOf($lines, '    steps:', $jobLine)
    if ($start -lt 0) { throw "ci.yml: jobs.$Job.steps not found" }
    $steps = [System.Collections.Generic.List[object]]::new()
    $step = $null; $block = $null
    for ($i = $start + 1; $i -lt $lines.Count; $i++) {
      $l = $lines[$i]
      if ($l.Trim() -eq '') { if ($block -eq 'run') { $step.run.Add('') }; continue }
      if ($l -notmatch '^      ') { break }   # left the steps list
      if ($l -match '^      - (.*)$') {
        $step = [pscustomobject]@{ name = $null; uses = $null; shell = $null; with = @{}; env = @{}; run = [System.Collections.Generic.List[string]]::new() }
        $steps.Add($step); $block = $null
        $l = '        ' + $Matches[1]
      }
      if ($l -match '^          (.*)$') {
        $body = $Matches[1]
        if ($block -eq 'run') { $step.run.Add($body) }
        elseif ($block -in 'with', 'env') {
          if ($body -notmatch '^([\w-]+): (.+)$') { throw "ci.yml line $($i + 1): bad $block entry" }
          $step.$block[$Matches[1]] = $Matches[2]
        }
        else { throw "ci.yml line $($i + 1): unexpected indentation" }
        continue
      }
      if ($l -notmatch '^        ([\w-]+):(?: (.*))?$') { throw "ci.yml line $($i + 1): cannot read step key" }
      $key = $Matches[1]; $value = $Matches[2]
      $block = $null
      if ($key -eq 'run') { if ($value -eq '|') { $block = 'run' } else { $step.run.Add($value) } }
      elseif ($key -in 'with', 'env') { if ($value) { throw "ci.yml line $($i + 1): inline $key" }; $block = $key }
      elseif ($key -in 'name', 'uses', 'shell') { $step.$key = $value -replace '\s+#.*$' }
      else { $step | Add-Member -NotePropertyName $key -NotePropertyValue $value -Force }   # keys the tests do not read, such as working-directory
    }
    return $steps
  }

  function script:Get-RunAst($Step) {
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseInput(($Step.run -join "`n"), [ref]$null, [ref]$errors)
    $errors | Should -BeNullOrEmpty -Because "step '$($Step.name)' run block must be valid PowerShell"
    return $ast
  }

  # Named parameters of a CommandAst: "-Name value" gives the value's text, a bare switch gives $true.
  function script:Get-CommandParams($Command) {
    $result = [ordered]@{}
    $els = $Command.CommandElements
    for ($i = 1; $i -lt $els.Count; $i++) {
      if ($els[$i] -isnot [System.Management.Automation.Language.CommandParameterAst]) { continue }
      $name = $els[$i].ParameterName
      if ($i + 1 -lt $els.Count -and $els[$i + 1] -isnot [System.Management.Automation.Language.CommandParameterAst]) {
        $i++
        $result[$name] = $els[$i].Extent.Text
      }
      else { $result[$name] = $true }
    }
    return $result
  }

  $script:Steps = Get-CiSteps 'build'
  $script:PrivacySteps = Get-CiSteps 'privacy'
}

Describe 'ci workflow' {
  It 'Pester step imports Pester 5.x only and fails unless the overall result is Passed' {
    $step = @($script:Steps | Where-Object { $_.name -eq 'Pester tests' })
    $step | Should -HaveCount 1
    $step[0].shell | Should -Be 'pwsh'
    $ast = Get-RunAst $step[0]
    $cmds = $ast.FindAll({ $args[0] -is [System.Management.Automation.Language.CommandAst] }, $true)
    $import = @($cmds | Where-Object { $_.GetCommandName() -eq 'Import-Module' })
    $import | Should -HaveCount 1
    $p = Get-CommandParams $import[0]
    $p.MinimumVersion | Should -Be '5.0'
    $p.MaximumVersion | Should -Match '^5\.'
    $invoke = @($cmds | Where-Object { $_.GetCommandName() -eq 'Invoke-Pester' })
    $invoke | Should -HaveCount 1
    $invoke[0].Parent.Parent.Left.Extent.Text | Should -Be '$r' -Because 'the Invoke-Pester result is captured'
    (Get-CommandParams $invoke[0]).Contains('PassThru') | Should -BeTrue
    $ifs = @($ast.FindAll({ $args[0] -is [System.Management.Automation.Language.IfStatementAst] }, $true))
    $guard = @($ifs | Where-Object { $_.Clauses[0].Item1.Extent.Text -eq "`$r.Result -ne 'Passed'" })
    $guard | Should -HaveCount 1
    $guard[0].Clauses[0].Item2.Extent.Text | Should -Match 'exit 1'
  }

  It 'the private patterns reach only the privacy job, which runs no other code' {
    $script:PrivacySteps | Should -HaveCount 2
    foreach ($s in $script:Steps) { $s.env.Keys | Should -Not -Contain 'PRIVACY_PATTERNS' }
    $text = [System.IO.File]::ReadAllText((Join-Path $script:Root '.github\workflows\ci.yml'))
    [regex]::Matches($text, 'secrets\.').Count | Should -Be 1
    $text | Should -Match '(?m)^permissions:\r?\n  contents: read\r?$'
  }

  It 'every action is pinned to a commit' {
    $uses = @($script:Steps + $script:PrivacySteps | Where-Object { $_.uses } | ForEach-Object { $_.uses })
    $uses.Count | Should -BeGreaterThan 0
    foreach ($u in $uses) { $u | Should -Match '^[\w-]+/[\w-]+@[0-9a-f]{40}$' }
  }

  It 'checkout fetches full history before the privacy step runs' {
    $names = @($script:PrivacySteps | ForEach-Object { if ($_.name) { $_.name } else { $_.uses } })
    $checkout = [Array]::FindIndex([string[]]$names, [Predicate[string]] { $args[0] -like 'actions/checkout@*' })
    $privacy = [Array]::IndexOf($names, 'Privacy scan (tree and history)')
    $checkout | Should -BeGreaterOrEqual 0
    $privacy | Should -BeGreaterThan $checkout
    $script:PrivacySteps[$checkout].with['fetch-depth'] | Should -Be '0' -Because 'History mode needs every commit'
  }

  It 'privacy step runs Tree then History from the PRIVACY_PATTERNS secret, with parameters the script accepts, and propagates each exit code' {
    $step = @($script:PrivacySteps | Where-Object { $_.name -eq 'Privacy scan (tree and history)' })
    $step | Should -HaveCount 1
    $step = $step[0]
    $step.shell | Should -Be 'pwsh'
    $step.env['PRIVACY_PATTERNS'] | Should -Be '${{ secrets.PRIVACY_PATTERNS }}'

    $scanParams = (Get-Command $script:ScanPath).Parameters
    $modes = ($scanParams['Mode'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }).ValidValues

    $ast = Get-RunAst $step
    $statements = @($ast.EndBlock.Statements)
    # first: refuse to run without the secret
    $statements[0] | Should -BeOfType [System.Management.Automation.Language.IfStatementAst]
    $statements[0].Clauses[0].Item1.Extent.Text | Should -Be '-not $env:PRIVACY_PATTERNS'
    $statements[0].Clauses[0].Item2.Extent.Text | Should -Match 'exit 1'

    $scans = @()
    for ($i = 1; $i -lt $statements.Count; $i++) {
      if ($statements[$i] -isnot [System.Management.Automation.Language.PipelineAst]) { continue }
      $cmd = $statements[$i].PipelineElements[0]
      if ($cmd -isnot [System.Management.Automation.Language.CommandAst] -or $cmd.GetCommandName() -ne './scripts/privacy-scan.ps1') { continue }
      $p = Get-CommandParams $cmd
      foreach ($name in $p.Keys) { $scanParams.Keys | Should -Contain $name -Because "ci.yml passes -$name" }
      $modes | Should -Contain $p.Mode
      $p.PatternsFromEnv | Should -Be 'PRIVACY_PATTERNS'
      $step.env.Keys | Should -Contain $p.PatternsFromEnv
      $p.Contains('PatternFile') | Should -BeFalse
      # the statement after each scan hands a nonzero exit code to the runner
      $after = $statements[$i + 1].Extent.Text
      if ($i + 1 -eq $statements.Count - 1) { $after | Should -Be 'exit $LASTEXITCODE' }
      else { $after | Should -Be 'if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }' }
      $scans += $p.Mode
    }
    $scans | Should -Be @('Tree', 'History')
  }
}

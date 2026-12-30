param([Parameter(Mandatory)][string]$Executable)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $Executable).Path
$run = Join-Path ([IO.Path]::GetTempPath()) ('tetra-git-' + [guid]::NewGuid().ToString('N'))
$repo = Join-Path $run 'sample-project'
[void][IO.Directory]::CreateDirectory($repo)

function Invoke-FixtureGit {
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & git -C $repo -c core.hooksPath=NUL -c core.autocrlf=false -c commit.gpgSign=false @args 2>&1
        $code = $LASTEXITCODE
    } finally { $ErrorActionPreference = $prev }
    if ($code -ne 0) { throw ($output -join [Environment]::NewLine) }
}

$text = Join-Path $repo '镜头.md'
Invoke-FixtureGit init --initial-branch=main --template=
[IO.File]::WriteAllLines($text, @('星盘镜头', 'base line'))
[IO.File]::WriteAllLines((Join-Path $repo '.gitignore'), @('cache.local'))
Invoke-FixtureGit add --all
Invoke-FixtureGit -c user.email=tetra@example.invalid -c 'user.name=TETRA Fixture' commit -m 'Fixture'
Invoke-FixtureGit switch -c feature/conflict
[IO.File]::WriteAllLines($text, @('星盘镜头', 'branch conflict'))
Invoke-FixtureGit add --all
Invoke-FixtureGit -c user.email=tetra@example.invalid -c 'user.name=TETRA Fixture' commit -m 'Conflicting fixture'
Invoke-FixtureGit switch main
[IO.File]::WriteAllLines($text, @('星盘镜头', 'staged line'))
Invoke-FixtureGit add --all
[IO.File]::WriteAllLines($text, @('星盘镜头', 'working line'))
[IO.File]::WriteAllLines((Join-Path $repo '新增 [草稿].txt'), @('未跟踪的镜头说明'))

$report = Join-Path $run 'report.json'
$arguments = '--check-window "' + $report + '" "' + $repo + '"'
$process = Start-Process -FilePath $exe -ArgumentList $arguments -WindowStyle Hidden -PassThru
if (!$process.WaitForExit(180000)) { throw "Git window verification timed out. Fixture at $run" }
$payload = Get-Content -LiteralPath $report -Raw
$result = ConvertFrom-Json $payload
if (!$result.ok -or !$result.gitView -or !$result.registration.cliEnabled -or !$result.pipelineFlow -or
    !$result.arenaWorkbench -or !$result.workflowChecks -or !$result.workflowLoop -or
    !$result.independentTests -or !$result.taskCenterRefresh -or !$result.developmentPlan -or
    !$result.developmentQueue -or !$result.restartRecovery -or !$result.parallelSchedule -or
    !$result.worktreeIsolation -or !$result.batchIntegration) { throw $payload }
if ((& git -C $repo branch --show-current) -ne 'main' -or
    !([IO.File]::ReadAllText($text).Contains('working line')) -or
    (Test-Path -LiteralPath (Join-Path $run 'review-copy'))) {
    throw "Fixture state mismatch at $run"
}
$result | Add-Member -NotePropertyName reportDirectory -NotePropertyValue $run -PassThru | ConvertTo-Json -Depth 10 -Compress

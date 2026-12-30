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
function Wait-TetraVerifiedWindow {
    param([System.Diagnostics.Process]$Process, [string]$Directory, [int]$FirstMs=180000,
          [int]$FinishMs=30000, [int]$IntegrationMs=90000)
    $start = $Process.StartTime.ToUniversalTime()
    $late = !$Process.WaitForExit($FirstMs)
    $waitedForIntegration = $false
    if ($late) {
        # A slow Git run may still be between the parallel and integration screenshots.
        $prior = Get-Item -LiteralPath (Join-Path $Directory 'report.parallel.png') -ErrorAction SilentlyContinue
        $lastPath = Join-Path $Directory 'report.integration.png'
        $last = Get-Item -LiteralPath $lastPath -ErrorAction SilentlyContinue
        if (!$prior -or !$prior.Length -or $prior.LastWriteTimeUtc -lt $start -or
            $prior.LastWriteTimeUtc -gt [datetime]::UtcNow) {
            throw "Window deadline passed without parallel evidence at $Directory"
        }
        if (!$last -and ([datetime]::UtcNow - $prior.LastWriteTimeUtc).TotalMilliseconds -le $IntegrationMs) {
            $waitedForIntegration = $true
            $clock = [Diagnostics.Stopwatch]::StartNew()
            do {
                $exited = $Process.WaitForExit([Math]::Min(200, [int]$IntegrationMs))
                $last = Get-Item -LiteralPath $lastPath -ErrorAction SilentlyContinue
            } while (!$last -and !$exited -and $clock.ElapsedMilliseconds -lt $IntegrationMs)
        }
        if (!$last -or !$last.Length -or $last.LastWriteTimeUtc -le $prior.LastWriteTimeUtc -or
            $last.LastWriteTimeUtc -gt [datetime]::UtcNow -or
            ([datetime]::UtcNow - $last.LastWriteTimeUtc).TotalMilliseconds -gt $FinishMs) {
            throw "Window deadline passed without recent final integration evidence at $Directory"
        }
        if (!$Process.WaitForExit($FinishMs)) { throw "Window finalization timeout at $Directory" }
    }
    if ($Process.ExitCode -ne 0) { throw "Window host exited $($Process.ExitCode) at $Directory" }
    [ordered]@{pid=$Process.Id;startUtc=$start;endUtc=$Process.ExitTime.ToUniversalTime()
        elapsedMs=($Process.ExitTime.ToUniversalTime()-$start).TotalMilliseconds
        checkpointMs=$FirstMs;finishMs=$FinishMs;graceUsed=$late;exit=$Process.ExitCode
        integrationMs=$IntegrationMs;waitedForIntegration=$waitedForIntegration}
}
$process = Start-Process -FilePath $exe -ArgumentList $arguments -WindowStyle Hidden -PassThru
$receipt = Wait-TetraVerifiedWindow -Process $process -Directory $run
$receipt | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'window-timing.json')
$payload = Get-Content -LiteralPath $report -Raw
$result = ConvertFrom-Json $payload
$flags = @($result.PSObject.Properties | Where-Object { $_.Value -is [bool] })
if ($flags.Count -lt 26 -or @($flags | Where-Object { !$_.Value }).Count) { throw "Incomplete window report at $run" }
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

$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
function Invoke-Checked {
    param([scriptblock]$Cmd, [string]$Label)
    & $Cmd
    if ($LASTEXITCODE -ne 0) { throw "$Label failed with exit code $LASTEXITCODE" }
}
function Get-RelPath([string]$BaseDir, [string]$FullPath) {
    $base = $BaseDir.TrimEnd('\','/') + '\'
    if ($FullPath.StartsWith($base, [System.StringComparison]::OrdinalIgnoreCase)) {
        return $FullPath.Substring($base.Length)
    }
    $uBase = New-Object System.Uri($base)
    $uFull = New-Object System.Uri($FullPath)
    return [System.Uri]::UnescapeDataString($uBase.MakeRelativeUri($uFull).ToString()).Replace('/', '\')
}

$root=(Resolve-Path "$PSScriptRoot/../..").Path
$v=([xml](Get-Content "$PSScriptRoot/TETRA.csproj" -Raw)).Project.PropertyGroup.Version
$out="$root/outputs/release-$v-$(Get-Date -Format yyyyMMddHHmmss)"
$src="$out/source"
$app="$out/app"
New-Item -ItemType Directory $src|Out-Null
foreach($file in Get-Content "$PSScriptRoot/release-files.txt"){
    if([string]::IsNullOrWhiteSpace($file)){continue}
    if($file -match '\.\.|:|^[/\\]'){throw "Invalid release path $file"}
    New-Item -ItemType Directory (Split-Path "$src/$file") -Force|Out-Null
    Copy-Item -LiteralPath "$root/$file" -Destination "$src/$file"
}
[IO.Compression.ZipFile]::CreateFromDirectory($src,"$out/TETRA-Source-$v.zip")
$rev=(Get-FileHash "$out/TETRA-Source-$v.zip").Hash.ToLower()
Push-Location "$src/work/tetra-desktop"
try {
    Invoke-Checked { node verify-context.cjs } 'verify-context'
    Invoke-Checked { node verify-loop.cjs } 'verify-loop'
    Invoke-Checked { node verify-planner.cjs } 'verify-planner'
    Invoke-Checked { node verify-queue.cjs } 'verify-queue'
    Invoke-Checked { node verify-recovery.cjs } 'verify-recovery'
    Invoke-Checked { node verify-task-center.cjs } 'verify-task-center'
    Invoke-Checked { node verify-parallel.cjs } 'verify-parallel'
    Invoke-Checked { node verify-rev3.cjs } 'verify-rev3'
    Invoke-Checked { node build.cjs } 'build.cjs'
    Invoke-Checked { dotnet run --project ../tetra-desktop.Tests -c Release } 'tetra-desktop.Tests'
    Invoke-Checked { dotnet publish TETRA.csproj -p:DebugType=None -p:DebugSymbols=false -c Release -o $app -p:SourceRevisionId=$rev --no-restore } 'publish TETRA'
    Copy-Item "$src/docs/RC2.md","$src/docs/RC3.md","$src/docs/RC4.md" $app
    Copy-Item "$src/LICENSE","$src/NOTICE","$src/TRADEMARK.md","$src/ASSETS-LICENSE.md","$src/THIRD-PARTY-NOTICES.txt" $app
    "Source: TETRA-Source-$v.zip SHA256 $rev" | Set-Content "$app/BUILD.txt"
    $zip="$out/TETRA-Windows-x64-v$v.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($app,$zip)
    Invoke-Checked { dotnet publish ../tetra-setup/Setup.csproj -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -p:Payload=$zip -p:Version=$v -o "$out/setup" } 'publish Setup'
    $exe="$out/TETRA-Setup-$v.exe"
    Copy-Item "$out/setup/TETRA-Setup.exe" $exe
    $target="$out/test-install"
    foreach($expected in 0,2){
        $proc=Start-Process -FilePath $exe -ArgumentList "--test-install `"$target`"" -Wait -PassThru -WindowStyle Hidden
        if ($proc.ExitCode -ne $expected){throw "Installer exit $($proc.ExitCode)"}
    }
    foreach($file in Get-ChildItem $app -File -Recurse){
        $dest=Join-Path $target (Get-RelPath $app $file.FullName)
        if((Get-FileHash $dest).Hash -ne (Get-FileHash $file.FullName).Hash){throw "Mismatch $dest"}
    }
    & "$PSScriptRoot/verify-git-window.ps1" -Executable "$target/TETRA.exe" | Tee-Object "$out/window.json"
    if ($LASTEXITCODE -ne 0) { throw "verify-git-window failed" }
    Get-ChildItem "$out/TETRA-*" -File|ForEach-Object {"$((Get-FileHash $_).Hash.ToLower())  $($_.Name)"}|Set-Content "$out/SHA256SUMS.txt"
    "Verified $out"
} finally {Pop-Location}

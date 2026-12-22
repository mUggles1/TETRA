#requires -Version 7
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$root=(Resolve-Path "$PSScriptRoot/../..").Path
$v=([xml](Get-Content "$PSScriptRoot/TETRA.csproj" -Raw)).Project.PropertyGroup.Version
$out="$root/outputs/release-$v-$(Get-Date -Format yyyyMMddHHmmss)"
$src="$out/source"
$app="$out/app"
New-Item -ItemType Directory $src|Out-Null
foreach($file in Get-Content "$PSScriptRoot/release-files.txt"){
    if($file -match '\.\.|:|^[/\\]'){throw "Invalid release path $file"}
    New-Item -ItemType Directory (Split-Path "$src/$file") -Force|Out-Null
    Copy-Item -LiteralPath "$root/$file" -Destination "$src/$file"
}
[IO.Compression.ZipFile]::CreateFromDirectory($src,"$out/TETRA-Source-$v.zip")
$rev=(Get-FileHash "$out/TETRA-Source-$v.zip").Hash.ToLower()
Push-Location "$src/work/tetra-desktop"
try {
    node verify-context.cjs
    node build.cjs
    dotnet run --project ../tetra-desktop.Tests -c Release
    dotnet publish TETRA.csproj -p:DebugType=None -p:DebugSymbols=false -c Release -o $app -p:SourceRevisionId=$rev --no-restore
    Copy-Item "$src/docs/RC1.md" $app
    Copy-Item "$src/LICENSE","$src/NOTICE","$src/TRADEMARK.md","$src/ASSETS-LICENSE.md","$src/THIRD-PARTY-NOTICES.txt" $app
    "Source: TETRA-Source-$v.zip SHA256 $rev" | Set-Content "$app/BUILD.txt"
    $zip="$out/TETRA-Windows-x64-v$v.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($app,$zip)
    dotnet publish ../tetra-setup/Setup.csproj -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -p:Payload=$zip -p:Version=$v -o "$out/setup"
    $exe="$out/TETRA-Setup-$v.exe"
    Copy-Item "$out/setup/TETRA-Setup.exe" $exe
    $target="$out/test-install"
    foreach($expected in 0,2){
        $proc=Start-Process -FilePath $exe -ArgumentList "--test-install `"$target`"" -Wait -PassThru -WindowStyle Hidden
        if ($proc.ExitCode -ne $expected){throw "Installer exit $($proc.ExitCode)"}
    }
    foreach($file in Get-ChildItem $app -File -Recurse){
        $dest=Join-Path $target ([IO.Path]::GetRelativePath($app,$file.FullName))
        if((Get-FileHash $dest).Hash -ne (Get-FileHash $file.FullName).Hash){throw "Mismatch $dest"}
    }
    ./verify-git-window.ps1 -Executable "$target/TETRA.exe" |Tee-Object "$out/window.json"
    Get-ChildItem "$out/TETRA-*" -File|ForEach-Object {"$((Get-FileHash $_).Hash.ToLower())  $($_.Name)"}|Set-Content "$out/SHA256SUMS.txt"
    "Verified $out"
} finally {Pop-Location}

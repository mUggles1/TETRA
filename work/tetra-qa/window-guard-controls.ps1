#requires -Version 7
param([Parameter(Mandatory)][string]$Script,[Parameter(Mandatory)][string]$OutDir)
$ErrorActionPreference='Stop'
$tokens=$null
$errors=$null
$parsed=[Management.Automation.Language.Parser]::ParseFile((Resolve-Path $Script).Path,[ref]$tokens,[ref]$errors)
$func=$parsed.FindAll({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Wait-TetraVerifiedWindow'},$true)
if($errors.Count -or $func.Count -ne 1){throw 'parse guard'}
. ([scriptblock]::Create($func[0].Extent.Text))
$root=(New-Item -ItemType Directory -Path (Join-Path $OutDir ('timer-check-'+[guid]::NewGuid().ToString('N').Substring(0,6)))).FullName
@'
const fs=require('node:fs'),mode=process.argv[2];
if(mode==='normal')process.exit(0);
if(mode==='nonzero')process.exit(4);
if(mode!=='missing'){
 fs.writeFileSync('report.parallel.png','controlled marker');
 if(mode==='stale-parallel')fs.utimesSync('report.parallel.png',1,1);
 if(mode!=='parallel-only' && mode!=='stale-parallel')setTimeout(()=>{
   fs.writeFileSync('report.integration.png',mode==='empty'?'':'controlled marker');
   if(mode==='stale')fs.utimesSync('report.integration.png',1,1);
 },mode.startsWith('late-')?1550:150);
}
setTimeout(()=>process.exit(mode==='late-error'?4:0),mode==='stuck'?4000:1950);
'@ | Set-Content "$root/case.cjs"
$results=@(foreach($id in @('normal','nonzero','missing','empty','stale','stuck','progress',
                            'stale-parallel','parallel-only','late-progress','late-error')){
 $folder=New-Item -ItemType Directory "$root/$id"
 $p=Start-Process -FilePath (Get-Command node.exe).Source -WorkingDirectory $folder.FullName -ArgumentList @('"' + "$root/case.cjs" + '"', $id) -PassThru -WindowStyle Hidden
 $reason=$null;$v=$null
 try{$v=Wait-TetraVerifiedWindow -Process $p -Directory $folder.FullName -FirstMs 1250 -FinishMs 1700}
 catch{$reason=$_.Exception.Message}
 if(!$p.WaitForExit(5800)){throw "unexpected process $($p.Id)"}
 $ok=switch($id){
    'normal' {$v -and !$v.graceUsed -and !$reason}
    'nonzero' {$reason -like 'Window host exited 4*'}
    'stuck' {$reason -like 'Window finalization timeout*'}
    'progress' {$v.graceUsed -and !$reason}
    'late-progress' {$v.graceUsed -and $v.waitedForIntegration -and !$reason}
    'late-error' {$reason -like 'Window host exited 4*'}
    default {$reason -like 'Window deadline passed*'}
 }
 [ordered]@{mode=$id;ok=[bool]$ok;pid=$p.Id;received=if($reason){$reason.Replace($folder.FullName,'fixture')}elseif($v.graceUsed){'grace used'}else{'normal'}}
})
$results|ConvertTo-Json |Tee-Object "$OutDir/window-guard-controls.json"
if(@($results|Where-Object {!$_.ok}).Count){throw 'guard check failed'}

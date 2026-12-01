#requires -Version 7.5
# 从白名单本地依赖新建一个合成工程。验证现场采样年龄，不重用 B2 工程、描述符或其编译事件。
$ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
. "$PSScriptRoot/IsolatedProbePaths.ps1"
$area='E:/AI/BDTools/M7TestArea'; $run=[guid]::NewGuid().ToString('N'); $out="$area/p1-console-sample/$run"
Assert-PlainPath $area; [void][IO.Directory]::CreateDirectory("$area/p1-console-sample"); Assert-PlainPath "$area/p1-console-sample"
if(Test-Path $out){throw '需要全新工程'}
$project=[IO.Path]::GetFullPath("$out/UnityProject"); $events="$project/Temp/b2-events"
foreach($dir in 'UnityProject/Assets/Editor','UnityProject/ProjectSettings','UnityProject/Packages','logs','gi','tmp','upm','home','local','appdata'){[void][IO.Directory]::CreateDirectory("$out/$dir")}
$manifest="$area/b2-editor-run/UnityProject/Packages/manifest.json"; Assert-PlainPath $manifest
$m=Get-Content -Raw -LiteralPath $manifest | ConvertFrom-Json -AsHashtable
foreach($name in @($m.dependencies.Keys)){
    if($name -cnotmatch '\Acom\.unity\.[a-z0-9.-]+\z'){throw '未识别的包'}
    if($m.dependencies[$name] -like 'file:*'){
        $dir="$area/b1-console-run/deps/$name"; Assert-PlainPackage $dir
        $m.dependencies[$name]='file:'+([IO.Path]::GetRelativePath("$project/Packages",$dir).Replace('\','/'))
    }elseif($m.dependencies[$name] -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+\z'){throw '不接受外部包来源'}
}
[IO.File]::WriteAllText("$project/Packages/manifest.json",($m | ConvertTo-Json -Depth 5))
[IO.File]::WriteAllText("$project/ProjectSettings/ProjectVersion.txt","m_EditorVersion: 6000.6.0f1`n")
[IO.File]::WriteAllText("$project/Assets/B2Subject.cs","internal class B2Subject {}`n")
Copy-Item -LiteralPath "$PSScriptRoot/fixtures/B2CompilationWitness.cs" -Destination "$project/Assets/Editor/"
$si=[Diagnostics.ProcessStartInfo]::new('D:/Unity文件夹/6000.6.0f1/Editor/Unity.exe'); $si.UseShellExecute=$false;$si.CreateNoWindow=$true;$si.WindowStyle='Hidden';$si.WorkingDirectory=$project
foreach($entry in @{TEMP='tmp';TMP='tmp';APPDATA='appdata';LOCALAPPDATA='local';USERPROFILE='home';HOME='home';UPM_CACHE_ROOT='upm'}.GetEnumerator()){$si.Environment[$entry.Key]="$out/$($entry.Value)"}
$si.Environment['BDTOOL_B2_WITNESS_ROOT']=$project; $si.Environment['BDTOOL_P1_SAMPLE_RUN']='1'; $si.Environment['UNITY_LOG_FILE']="$out/logs/editor.log"
foreach($arg in @('-batchmode','-nographics','-projectPath',$project,'-logFile',"$out/logs/editor.log",'-upmLogFile',"$out/logs/upm.log",'-crash-report-folder',"$out/logs/crash",'-giCustomCacheLocation',"$out/gi",'-disable-assembly-updater')){$si.ArgumentList.Add($arg)}
$proc=[Diagnostics.Process]::Start($si)
try{
    $clock=[Diagnostics.Stopwatch]::StartNew()
    do{
        if($proc.HasExited -or $clock.Elapsed.TotalSeconds -gt 240){throw "无法证明隔离工程、GI 及描述符均就绪；未发送操作。run=$run"}
        Start-Sleep -Seconds 1
    }until((Test-Path $events) -and (Select-String -LiteralPath $events -Pattern ' gi-verified$' -Quiet) -and (Test-Path "$project/Library/Pipeline/.unity-pipeline-port"))
    & "$PSScriptRoot/Test-OfficialEditorStatus.ps1" -SampleRun $run -EditorProcessId $proc.Id
    "P1_SAMPLE run=$run"
}finally{
    [IO.File]::WriteAllText("$out/end-test",'done'); if(!$proc.WaitForExit(15000)){$proc.Kill($true);$proc.WaitForExit();$proc.Dispose();throw "隔离进程未正常结束；run=$run"}; $code=$proc.ExitCode;$proc.Dispose();if($code){throw "Unity exit=$code run=$run"}
}

#requires -Version 7.5
# 默认验收样本年龄；诊断和直接路由实验可先独立预导入，再在同一工程验证在线身份。
[CmdletBinding()]
param([switch]$VerifyDiagnosis, [switch]$DirectStatusSample, [switch]$Preimport)
$ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
if ($VerifyDiagnosis -and $DirectStatusSample) { throw '在线公共诊断与直接路由实验分开运行' }
$requireBinding=$VerifyDiagnosis -or $DirectStatusSample
if ($Preimport -and !$requireBinding) { throw '-Preimport 须配合带身份门禁的模式' }
. "$PSScriptRoot/IsolatedProbePaths.ps1"
if ($requireBinding) {
    . "$PSScriptRoot/IsolatedEditorDiagnosisChecks.ps1"
    Assert-NoUnexpectedUnity
    if ($VerifyDiagnosis) { $null=Get-DiagnosisBuild }
}
$area='E:/AI/BDTools/M7TestArea'; $run=[guid]::NewGuid().ToString('N'); $out="$area/p1-console-sample/$run"
if ($requireBinding) { Assert-IsolatedProbePath $area } else { Assert-PlainPath $area }
[void][IO.Directory]::CreateDirectory("$area/p1-console-sample")
if ($requireBinding) { Assert-IsolatedProbePath "$area/p1-console-sample" } else { Assert-PlainPath "$area/p1-console-sample" }
if(Test-Path $out){throw '需要全新工程'}
$project=[IO.Path]::GetFullPath("$out/UnityProject"); $events="$project/Temp/b2-events"
foreach($dir in 'UnityProject/Assets/Editor','UnityProject/ProjectSettings','UnityProject/Packages','logs','gi','tmp','upm','home','local','appdata'){[void][IO.Directory]::CreateDirectory("$out/$dir")}
$manifest="$area/b2-editor-run/UnityProject/Packages/manifest.json"; if ($requireBinding) { Assert-IsolatedProbePath $manifest -File } else { Assert-PlainPath $manifest }
$m=Get-Content -Raw -LiteralPath $manifest | ConvertFrom-Json -AsHashtable
if ($requireBinding) {
    if ($m.Keys.Count -ne 1 -or !$m.Contains('dependencies') -or $m.dependencies['com.unity.pipeline'] -cnotlike 'file:*') {
        throw 'Official 启动模板须只包含 dependencies，并使用本地 Pipeline 包'
    }
}
foreach($name in @($m.dependencies.Keys)){
    if($name -cnotmatch '\Acom\.unity\.[a-z0-9.-]+\z'){throw '未识别的包'}
    if($m.dependencies[$name] -like 'file:*'){
        $dir="$area/b1-console-run/deps/$name"; if ($requireBinding) { Assert-IsolatedProbePath $dir }; Assert-PlainPackage $dir
        $m.dependencies[$name]='file:'+([IO.Path]::GetRelativePath("$project/Packages",$dir).Replace('\','/'))
    }elseif($m.dependencies[$name] -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+\z'){throw '不接受外部包来源'}
}
[IO.File]::WriteAllText("$project/Packages/manifest.json",($m | ConvertTo-Json -Depth 5))
[IO.File]::WriteAllText("$project/ProjectSettings/ProjectVersion.txt","m_EditorVersion: 6000.6.0f1`n")
[IO.File]::WriteAllText("$project/Assets/B2Subject.cs","internal class B2Subject {}`n")
if ($requireBinding) { Assert-IsolatedProbePath "$PSScriptRoot/fixtures/B2CompilationWitness.cs" -File }
Copy-Item -LiteralPath "$PSScriptRoot/fixtures/B2CompilationWitness.cs" -Destination "$project/Assets/Editor/"
if ($DirectStatusSample) {
    . "$PSScriptRoot/Invoke-BoundCompilationStatus.ps1"
    $fixture="$PSScriptRoot/fixtures/P1DirectCompilationWitness.cs"
    Assert-IsolatedProbePath $fixture -File
    [IO.File]::Copy($fixture,"$project/Assets/Editor/P1DirectCompilationWitness.cs",$false)
}
$editor='D:/Unity文件夹/6000.6.0f1/Editor/Unity.exe'
if ($requireBinding) {
    $editor=[IO.Path]::GetFullPath($editor)
    $si=New-IsolatedHostStart $editor $project $out
} else {
    $si=[Diagnostics.ProcessStartInfo]::new($editor); $si.UseShellExecute=$false;$si.CreateNoWindow=$true;$si.WindowStyle='Hidden';$si.WorkingDirectory=$project
}
$unityEnvironmentDirectories=@{TEMP='tmp';TMP='tmp';APPDATA='appdata';LOCALAPPDATA='local';USERPROFILE='home';HOME='home';UPM_CACHE_ROOT='upm'}
foreach($entry in $unityEnvironmentDirectories.GetEnumerator()){$si.Environment[$entry.Key]="$out/$($entry.Value)"}
if ($DirectStatusSample) { $si.Environment['BDTOOL_P1_DIRECT_RUN']='1' }
$si.Environment['BDTOOL_B2_WITNESS_ROOT']=$project; $si.Environment['BDTOOL_P1_SAMPLE_RUN']='1'; $si.Environment['UNITY_LOG_FILE']="$out/logs/editor.log"
foreach($arg in @('-batchmode','-nographics','-projectPath',$project,'-logFile',"$out/logs/editor.log",'-upmLogFile',"$out/logs/upm.log",'-crash-report-folder',"$out/logs/crash",'-giCustomCacheLocation',"$out/gi",'-disable-assembly-updater')){$si.ArgumentList.Add($arg)}
if ($requireBinding) {
    # 导入限定在 Editor 进程；不保留空闲 worker。是否唯一仍由运行时门禁核验。
    $diagnosisImportArguments=@('-refreshImportMode','InProcess','-desiredWorkerCount','1',
                               '-standbyWorkerCount','0','-idleWorkerShutdownDelay','1000')
    foreach ($arg in $diagnosisImportArguments) { $si.ArgumentList.Add($arg) }
    Initialize-IsolatedDiagnosisUserSettings $project
    if ($Preimport) {
        . "$PSScriptRoot/Invoke-OfficialPreimport.ps1"
        Invoke-OfficialPreimport $editor $project $out $unityEnvironmentDirectories $diagnosisImportArguments
    }
    Assert-NoUnexpectedUnity
    Assert-IsolatedProbePath $project
}
$proc=[Diagnostics.Process]::Start($si)
if ($requireBinding) {
    # 目标回调跨越 dotnet 宿主与 MCP 帧作用域，固定为启动器自己的 Editor 进程和绑定参数。
    $officialEditorProcess=$proc
    $officialEditorProject=$project
    $officialEditorExecutable=$editor
    $ready=$false
    $failedOperation=$false
    $phase='startup'
    try {
        $officialEditorBinding=Wait-IsolatedDiagnosisStartup $officialEditorProcess $officialEditorProject $out 'Official' $run {
            if (!(Test-IsolatedDiagnosisEvidenceFile $events) -or
                !(Select-String -LiteralPath $events -Pattern ' gi-verified$' -Quiet) -or
                (Get-Content -LiteralPath $events -Tail 1) -notmatch ' loaded$') {
                return @{evidence=$null; pending='未见本轮 Official E 盘夹具的 GI/loaded 见证'}
            }
            $descriptor="$officialEditorProject/Library/Pipeline/.unity-pipeline-port"
            if (!(Test-IsolatedDiagnosisEvidenceFile $descriptor)) {
                return @{evidence=$null; pending='未见本轮 Official 工程描述符'}
            }
            try {
                @{evidence=(Get-VerifiedOfficialBinding $officialEditorProject $officialEditorProcess.Id $officialEditorExecutable); pending=$null}
            } catch {
                @{evidence=$null; pending='Official 描述符、PID 或独占回环监听尚未通过绑定核验'}
            }
        }
        $phase='bound-main'
        Assert-OwnedDiagnosisEditor $officialEditorProcess $officialEditorProject $officialEditorExecutable
        $ready=$true
        $assertOfficial={
            if ($officialEditorProcess.HasExited -or (Get-VerifiedOfficialBinding $officialEditorProject $officialEditorProcess.Id $officialEditorExecutable) -cne $officialEditorBinding) { throw 'Official 绑定已改变' }
        }
        $phase='bound-operation'
        if ($DirectStatusSample) {
            # 端口来自本轮身份指纹，不随域重载切换实例，凭据只供同一回环请求在内存使用。
            $port=[int]($officialEditorBinding.Split('|')[-1])
            $direct=Invoke-BoundCompilationStatus $officialEditorProject $port $officialEditorProcess.Id $assertOfficial
        } else {
            $official=Test-IsolatedEditorDiagnosis 'official' $officialEditorProject $out @{} $assertOfficial
        }
    } catch {
        $failedOperation=$true
        throw "Official 阶段=$phase；run=$run；$($_.Exception.Message)"
    } finally {
        # 若收尾再次因绑定失败被拒绝，不让它覆盖真正失败的工作阶段。
        try { Stop-OwnedDiagnosisEditor $officialEditorProcess $officialEditorProject $officialEditorExecutable $out $ready }
        catch {
            if (!$failedOperation) { throw "Official 收尾失败；run=$run；$($_.Exception.Message)" }
            Write-Warning "Official 收尾另有异常；保留原始阶段错误。run=$run"
        }
    }
    Assert-NoUnexpectedUnity
    Assert-IsolatedProbePath $out
    if ($DirectStatusSample) {
        [ordered]@{run=$run;route='GET /api/editor_status';sample=$direct} | ConvertTo-Json -Depth 6
        if (!$direct.compilingWitnessed) { throw "未证明编译事件窗内取得 200/true。run=$run" }
        return
    }
    $offlinePath="$out/OfflineProject"
    if (Test-Path -LiteralPath $offlinePath) { throw '离线对照目录必须是新建的' }
    [void][IO.Directory]::CreateDirectory("$offlinePath/ProjectSettings")
    Assert-IsolatedProbePath "$offlinePath/ProjectSettings"
    [IO.File]::WriteAllText("$offlinePath/ProjectSettings/ProjectVersion.txt","m_EditorVersion: 6000.6.0f1`n")
    $offline=Test-IsolatedEditorDiagnosis 'offline' $offlinePath $out @{} {
        Assert-OfflineDiagnosisTarget $out $offlinePath
    }
    if ($official.buildSha256 -cne $offline.buildSha256) { throw 'Official 在线和离线对照构建不同' }
    [ordered]@{official=$official;offline=$offline} | ConvertTo-Json -Depth 12
    return
}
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

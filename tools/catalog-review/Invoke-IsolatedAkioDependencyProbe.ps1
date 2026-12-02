#requires -Version 7.5
[CmdletBinding(DefaultParameterSetName='Dependency')]
param([Parameter(Mandatory,ParameterSetName='Dependency')][ValidatePattern('\A[0-9a-f]{32}\z')][string]$NativeRun,
      [string]$Editor='D:/Unity文件夹/6000.6.0f1/Editor/Unity.exe',
      [string]$UnityCli='E:/AI/BDTools/BDTool/.tools/unity-cli/win-x64/unity-cli.exe',
      [Parameter(ParameterSetName='Dependency')][switch]$VerifyPublic,
      [Parameter(Mandatory,ParameterSetName='Diagnosis')][switch]$VerifyDiagnosis)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
# 此启动器仅供已具备 ADR0027 隔离夹具与相应本机版本的复跑环境；只复制合成链及其 GUID。
. "$PSScriptRoot/IsolatedProbePaths.ps1"
$area='E:/AI/BDTools/M7TestArea'; $base="$area/p1-akio-dependency"
if ($VerifyDiagnosis) {
    . "$PSScriptRoot/IsolatedEditorDiagnosisChecks.ps1"
    Assert-NoUnexpectedUnity
    $null=Get-DiagnosisBuild
    # 诊断只允许已审查的 Unity 安装；Akio CLI 仍由原门禁验证路径与已知二进制哈希。
    if ($Editor.Replace('\','/') -ine 'D:/Unity文件夹/6000.6.0f1/Editor/Unity.exe') { throw '诊断必须使用指定 Unity 6 安装' }
    Assert-IsolatedProbePath $area
} else { Assert-PlainPath $area }
[void][IO.Directory]::CreateDirectory($base)
if ($VerifyDiagnosis) { Assert-IsolatedProbePath $base } else { Assert-PlainPath $base }
$run=[guid]::NewGuid().ToString('N'); $out="$base/$run"; $project="$out/UnityProject"
if(Test-Path -LiteralPath $out){throw 'Refusing existing run'}
$source="$area/p1-dependency-index/$NativeRun/UnityProject/Assets/P1DependencyFixture"
$log="$out/logs/editor.log"; $bridge="$area/m9-1-unity6-20261128/Packages/com.akiojin.unity-cli-bridge"
foreach($dir in 'UnityProject/Assets/P1DependencyFixture','UnityProject/Assets/Editor','UnityProject/ProjectSettings','UnityProject/Packages','logs','gi','tmp','appdata','home','local','upm'){
    [void][IO.Directory]::CreateDirectory("$out/$dir")
}
if (!$VerifyDiagnosis) {
    foreach($name in 'Root.prefab','Middle.prefab','End.prefab','IndependentLeaf.txt'){
        foreach($suffix in '','.meta'){$file="$source/$name$suffix";Assert-PlainPath $file; Copy-Item -LiteralPath $file -Destination "$project/Assets/P1DependencyFixture/"}
    }
} else { Assert-IsolatedProbePath "$PSScriptRoot/fixtures/P1AkioGuard.cs" -File }
Copy-Item -LiteralPath "$PSScriptRoot/fixtures/P1AkioGuard.cs" -Destination "$project/Assets/Editor/"
[IO.File]::WriteAllText("$project/ProjectSettings/ProjectVersion.txt","m_EditorVersion: 6000.6.0f1`n")
# 从已验证的合成环境复用本地包，去掉 Official；不让另一个 Provider 的在线状态充当 Akio 证据。
$template="$area/b2-editor-run/UnityProject/Packages/manifest.json"; if ($VerifyDiagnosis) { Assert-IsolatedProbePath $template -File } else { Assert-PlainPath $template }
$m=Get-Content -LiteralPath $template -Raw|ConvertFrom-Json -AsHashtable
if ($VerifyDiagnosis -and ($m.Keys.Count -ne 1 -or !$m.Contains('dependencies'))) { throw 'Akio 启动模板须只包含 dependencies' }
[void]$m.dependencies.Remove('com.unity.pipeline')
foreach($name in @($m.dependencies.Keys)){
    if ($name -notmatch '\Acom\.unity\.[a-z0-9.-]+\z') {throw 'Unexpected package identifier'}
    if($m.dependencies[$name] -like 'file:*'){
        $dir="$area/b1-console-run/deps/$name"; if ($VerifyDiagnosis) { Assert-IsolatedProbePath $dir }; Assert-PlainPackage $dir
        $m.dependencies[$name]='file:'+([IO.Path]::GetRelativePath("$project/Packages",$dir).Replace('\','/'))
    } elseif ($VerifyDiagnosis -and $m.dependencies[$name] -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+\z') { throw '不接受外部包来源' }
}
if ($VerifyDiagnosis) { Assert-IsolatedProbePath $bridge }
Assert-PlainPackage $bridge
$m.dependencies['com.akiojin.unity-cli-bridge']='file:'+([IO.Path]::GetRelativePath("$project/Packages",$bridge).Replace('\','/'))
[IO.File]::WriteAllText("$project/Packages/manifest.json",($m|ConvertTo-Json -Depth 6))
$socket=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0); $socket.Start(); try{$port=$socket.LocalEndpoint.Port}finally{$socket.Stop()}
$editorExecutable=(Get-Item -LiteralPath $Editor).FullName
$info=if ($VerifyDiagnosis) { New-IsolatedHostStart $editorExecutable $project $out } else { [Diagnostics.ProcessStartInfo]::new($editorExecutable) }
$info.UseShellExecute=$false; $info.CreateNoWindow=$true; $info.WindowStyle='Hidden'; $info.WorkingDirectory=$project
foreach ($v in @{TEMP='tmp';TMP='tmp';APPDATA='appdata';LOCALAPPDATA='local';USERPROFILE='home';HOME='home';UPM_CACHE_ROOT='upm'}.GetEnumerator()){$info.Environment[$v.Key]="$out/$($v.Value)"}
# 避免外部设置改变本轮 Editor 的路由、日志或凭据位置。
foreach($key in @($info.Environment.Keys)){if($key -like 'UNITY_CLI_*'){[void]$info.Environment.Remove($key)}}
$info.Environment['UNITY_CLI_EDITORS_DIR']="$out/home/.unity-cli/editors"
[void]$info.Environment.Remove('UNITY_LOG_FILE'); $info.Environment['UNITY_CLI_ALLOW_BATCH_HOST']='1'; $info.Environment['UNITY_CLI_HOST']='127.0.0.1'; $info.Environment['UNITY_CLI_PORT_OVERRIDE']=[string]$port
foreach($arg in @('-batchmode','-nographics','-projectPath',$project,'-logFile',$log,'-upmLogFile',"$out/logs/upm.log",'-crash-report-folder',"$out/logs/crash",'-giCustomCacheLocation',"$out/gi",'-disable-assembly-updater','-executeMethod','P1AkioGuard.Begin')){$info.ArgumentList.Add($arg)}
if ($VerifyDiagnosis) {
    # 导入限定在 Editor 进程；不保留空闲 worker。是否唯一仍由运行时门禁核验。
    foreach ($arg in @('-refreshImportMode','InProcess','-desiredWorkerCount','1',
                        '-standbyWorkerCount','0','-idleWorkerShutdownDelay','1000')) {
        $info.ArgumentList.Add($arg)
    }
    Initialize-IsolatedDiagnosisUserSettings $project
    Assert-NoUnexpectedUnity
    Assert-IsolatedProbePath $project
}
$process=[Diagnostics.Process]::Start($info)
if ($VerifyDiagnosis) {
    # 等待回调直接引用启动器持有的 Editor，不依赖等待函数的同名 $Process 参数。
    $akioEditorProcess=$process
    $ready=$false
    try {
        $registration="$out/home/.unity-cli/editors/$($akioEditorProcess.Id).json"
        $null=Wait-IsolatedDiagnosisStartup $akioEditorProcess $project $out 'Akio' $run {
            if (!(Test-IsolatedDiagnosisEvidenceFile $log) -or
                !(Select-String -LiteralPath $log -Pattern '^P1_AKIO_BOUND gi=verified$' -Quiet)) {
                return @{evidence=$null; pending='未见本轮 Akio E 盘夹具的 GI/绑定见证'}
            }
            if (!(Test-IsolatedDiagnosisEvidenceFile $registration)) {
                return @{evidence=$null; pending='未见本轮 Akio PID 注册文件'}
            }
            if (!(Get-NetTCPConnection -State Listen -LocalAddress 127.0.0.1 -LocalPort $port -OwningProcess $akioEditorProcess.Id -ErrorAction SilentlyContinue)) {
                return @{evidence=$null; pending='未见本轮 Akio PID 的回环监听'}
            }
            @{evidence=$true; pending=$null}
        }
        Assert-OwnedDiagnosisEditor $akioEditorProcess $project $editorExecutable
        $ready=$true
        & "$PSScriptRoot/Test-AkioForwardDependency.ps1" -UnityCli $UnityCli -Project $project -EditorProcessId $akioEditorProcess.Id -Port $port -VerifyDiagnosis
    } finally {
        Stop-OwnedDiagnosisEditor $akioEditorProcess $project $editorExecutable $out $ready
    }
    return
}
try {
    $watch=[Diagnostics.Stopwatch]::StartNew()
    do {
        if($process.HasExited -or $watch.Elapsed.TotalSeconds -ge 240){throw "Editor gate failed: $log"}
        Start-Sleep -Seconds 2
        $bound=(Test-Path $log) -and (Select-String -LiteralPath $log -Pattern '^P1_AKIO_BOUND gi=verified$' -Quiet)
    } until($bound -and (Get-NetTCPConnection -State Listen -LocalAddress 127.0.0.1 -LocalPort $port -OwningProcess $process.Id -ErrorAction SilentlyContinue))
    $before=@(Get-ProjectInventory $project | Sort-Object -CaseSensitive)
    & "$PSScriptRoot/Test-AkioForwardDependency.ps1" -UnityCli $UnityCli -Project $project -EditorProcessId $process.Id -Port $port -VerifyPublic:$VerifyPublic
    $after=@(Get-ProjectInventory $project | Sort-Object -CaseSensitive)
    if(Compare-Object -ReferenceObject $before -DifferenceObject $after -CaseSensitive){throw 'Persistent project inventory changed during reads'}
    "P1_AKIO_INVENTORY files=$($after.Count) changed=0 run=$run"
} finally {
    # 只通知本轮持有的进程；若绑定失败或异常退出，最多清理自己启动的这棵进程树。
    [IO.File]::WriteAllText("$out/end-test",'done'); if(!$process.WaitForExit(20000)){$process.Kill($true);$process.WaitForExit(); $process.Dispose(); throw "Bound editor did not exit cleanly: $out"}
    $code=$process.ExitCode; $process.Dispose(); if($code){throw "Unity exit $code : $log"}
}

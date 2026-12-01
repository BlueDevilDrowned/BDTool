#requires -Version 7.5
[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{32}\z')][string]$NativeRun,
      [string]$Editor='D:/Unity文件夹/6000.6.0f1/Editor/Unity.exe',
      [string]$UnityCli='E:/AI/BDTools/BDTool/.tools/unity-cli/win-x64/unity-cli.exe',
      [switch]$VerifyPublic)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
# 此启动器仅供已具备 ADR0027 隔离夹具与相应本机版本的复跑环境；只复制合成链及其 GUID。
function Assert-PlainPath([string]$Path) {
    $item=Get-Item -LiteralPath $Path -Force
    while ($null -ne $item) {
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {throw 'Unexpected reparse point'}
        if ($item -is [IO.FileInfo]) {$item=$item.Directory} else {$item=$item.Parent}
    }
}
# 本地 UPM 包会由 Unity 递归读取；不允许包内链接把导入带出隔离区。
function Assert-PlainPackage([string]$Path) {
    Assert-PlainPath $Path
    $stack=[Collections.Generic.Stack[string]]::new(); $stack.Push($Path)
    while($stack.Count) {
        foreach($item in [IO.DirectoryInfo]::new($stack.Pop()).EnumerateFileSystemInfos()) {
            if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Reparse entry in a local UPM package'}
            if($item -is [IO.DirectoryInfo]){$stack.Push($item.FullName)}
        }
    }
}
# 仅比较已启动并完成导入后、读取前后的持久工程内容，不把 Library 或临时输出算作工程改动。
function Get-ProjectInventory([string]$Project) {
    $stack=[Collections.Generic.Stack[string]]::new(); $stack.Push($Project)
    while($stack.Count){
        foreach($item in [IO.DirectoryInfo]::new($stack.Pop()).EnumerateFileSystemInfos()){
            $relative=[IO.Path]::GetRelativePath($Project,$item.FullName).Replace('\','/')
            # Unity/ 是本机批处理启动后生成的缓存/许可目录，不读取其中私有内容。
            if($relative -cin @('Library','Temp','Logs','Unity','.bdtool/state/activity')){continue}
            if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Unexpected link in project inventory'}
            if($item -is [IO.DirectoryInfo]){$stack.Push($item.FullName);continue}
            $relative + '|' + (Get-FileHash -Algorithm SHA256 -LiteralPath $item.FullName).Hash
        }
    }
}
$area='E:/AI/BDTools/M7TestArea'; $base="$area/p1-akio-dependency"
Assert-PlainPath $area
[void][IO.Directory]::CreateDirectory($base); Assert-PlainPath $base
$run=[guid]::NewGuid().ToString('N'); $out="$base/$run"; $project="$out/UnityProject"
if(Test-Path -LiteralPath $out){throw 'Refusing existing run'}
$source="$area/p1-dependency-index/$NativeRun/UnityProject/Assets/P1DependencyFixture"
$log="$out/logs/editor.log"; $bridge="$area/m9-1-unity6-20261128/Packages/com.akiojin.unity-cli-bridge"
foreach($dir in 'UnityProject/Assets/P1DependencyFixture','UnityProject/Assets/Editor','UnityProject/ProjectSettings','UnityProject/Packages','logs','gi','tmp','appdata','home','local','upm'){
    [void][IO.Directory]::CreateDirectory("$out/$dir")
}
foreach($name in 'Root.prefab','Middle.prefab','End.prefab','IndependentLeaf.txt'){
    foreach($suffix in '','.meta'){$file="$source/$name$suffix";Assert-PlainPath $file; Copy-Item -LiteralPath $file -Destination "$project/Assets/P1DependencyFixture/"}
}
Copy-Item -LiteralPath "$PSScriptRoot/fixtures/P1AkioGuard.cs" -Destination "$project/Assets/Editor/"
[IO.File]::WriteAllText("$project/ProjectSettings/ProjectVersion.txt","m_EditorVersion: 6000.6.0f1`n")
# 从已验证的合成环境复用本地包，去掉 Official；不让另一个 Provider 的在线状态充当 Akio 证据。
$template="$area/b2-editor-run/UnityProject/Packages/manifest.json"; Assert-PlainPath $template
$m=Get-Content -LiteralPath $template -Raw|ConvertFrom-Json -AsHashtable
[void]$m.dependencies.Remove('com.unity.pipeline')
foreach($name in @($m.dependencies.Keys)){
    if ($name -notmatch '\Acom\.unity\.[a-z0-9.-]+\z') {throw 'Unexpected package identifier'}
    if($m.dependencies[$name] -like 'file:*'){
        $dir="$area/b1-console-run/deps/$name"; Assert-PlainPackage $dir
        $m.dependencies[$name]='file:'+([IO.Path]::GetRelativePath("$project/Packages",$dir).Replace('\','/'))
    }
}
Assert-PlainPackage $bridge
$m.dependencies['com.akiojin.unity-cli-bridge']='file:'+([IO.Path]::GetRelativePath("$project/Packages",$bridge).Replace('\','/'))
[IO.File]::WriteAllText("$project/Packages/manifest.json",($m|ConvertTo-Json -Depth 6))
$socket=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0); $socket.Start(); try{$port=$socket.LocalEndpoint.Port}finally{$socket.Stop()}
$info=[Diagnostics.ProcessStartInfo]::new((Get-Item -LiteralPath $Editor).FullName)
$info.UseShellExecute=$false; $info.CreateNoWindow=$true; $info.WindowStyle='Hidden'; $info.WorkingDirectory=$project
foreach ($v in @{TEMP='tmp';TMP='tmp';APPDATA='appdata';LOCALAPPDATA='local';USERPROFILE='home';HOME='home';UPM_CACHE_ROOT='upm'}.GetEnumerator()){$info.Environment[$v.Key]="$out/$($v.Value)"}
# 避免外部设置改变本轮 Editor 的路由、日志或凭据位置。
foreach($key in @($info.Environment.Keys)){if($key -like 'UNITY_CLI_*'){[void]$info.Environment.Remove($key)}}
$info.Environment['UNITY_CLI_EDITORS_DIR']="$out/home/.unity-cli/editors"
[void]$info.Environment.Remove('UNITY_LOG_FILE'); $info.Environment['UNITY_CLI_ALLOW_BATCH_HOST']='1'; $info.Environment['UNITY_CLI_HOST']='127.0.0.1'; $info.Environment['UNITY_CLI_PORT_OVERRIDE']=[string]$port
foreach($arg in @('-batchmode','-nographics','-projectPath',$project,'-logFile',$log,'-upmLogFile',"$out/logs/upm.log",'-crash-report-folder',"$out/logs/crash",'-giCustomCacheLocation',"$out/gi",'-disable-assembly-updater','-executeMethod','P1AkioGuard.Begin')){$info.ArgumentList.Add($arg)}
$process=[Diagnostics.Process]::Start($info)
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

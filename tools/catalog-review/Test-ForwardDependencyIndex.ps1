#requires -Version 7.5
[CmdletBinding()]
param([string]$Editor = 'D:/Unity文件夹/6000.6.0f1/Editor/Unity.exe')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# 在创建任何文件前排除祖先联接；每轮新建工程，不清空或复用已有工程。
function Assert-PlainDirectory([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force
    while ($null -ne $item) {
        if ($item -isnot [IO.DirectoryInfo] -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Not a plain directory: $($item.FullName)"
        }
        $item = $item.Parent
    }
}
$area = 'E:/AI/BDTools/M7TestArea'
Assert-PlainDirectory $area
$root = Join-Path $area 'p1-dependency-index'
[void][IO.Directory]::CreateDirectory($root)
Assert-PlainDirectory $root
$id = [guid]::NewGuid().ToString('N')
$out = Join-Path $root $id
if (Test-Path -LiteralPath $out) { throw 'Run directory already exists' }
$project = Join-Path $out 'UnityProject'
foreach ($name in 'UnityProject/Assets/Editor','UnityProject/Packages','UnityProject/ProjectSettings','logs','tmp','home','gi','local','appdata','upm') {
    [void][IO.Directory]::CreateDirectory((Join-Path $out $name))
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'fixtures/P1DependencyProbe.cs') -Destination "$project/Assets/Editor/"
[IO.File]::WriteAllText("$project/Packages/manifest.json", '{"dependencies":{}}')
[IO.File]::WriteAllText("$project/ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 6000.6.0f1`n")
$log = Join-Path $out 'logs/editor.log'
# 只为新进程传递路径；不改全局设置，批处理入口在项目内部再次核实绑定。
$info = [Diagnostics.ProcessStartInfo]::new((Get-Item -LiteralPath $Editor).FullName)
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$info.WorkingDirectory = $project
foreach ($pair in @{TEMP='tmp';TMP='tmp';USERPROFILE='home';APPDATA='appdata';LOCALAPPDATA='local';UPM_CACHE_ROOT='upm'}.GetEnumerator()) {
    $info.Environment[$pair.Key] = Join-Path $out $pair.Value
}
# 不给所有子进程共用同一个日志文件；根 Editor 用 -logFile，导入 worker 使用工程 Logs。
[void]$info.Environment.Remove('UNITY_LOG_FILE')
foreach ($arg in @('-batchmode','-nographics','-quit','-projectPath',$project,'-logFile',$log,'-upmLogFile',"$out/logs/upm.log",'-crash-report-folder',"$out/logs/crash",'-giCustomCacheLocation',"$out/gi",'-disable-assembly-updater','-executeMethod','P1DependencyProbe.Run')) {
    $info.ArgumentList.Add($arg)
}
$editorProcess = [Diagnostics.Process]::Start($info)
try {
    if (-not $editorProcess.WaitForExit(300000)) {
        $editorProcess.Kill($true)
        throw "Timeout in fresh isolation directory: $out"
    }
    if ($editorProcess.ExitCode -ne 0) { throw "Unity exited $($editorProcess.ExitCode); see $log" }
} finally { $editorProcess.Dispose() }
$lines = Get-Content -LiteralPath $log
$witness = @($lines | Where-Object { $_ -cmatch '^P1_DEPENDENCY_PASS ' })
if ($witness.Count -ne 1) { throw "Expected one successful probe marker: $log" }
if ($witness[0] -cnotmatch ' gi=verified$') { throw 'Effective GI cache path not verified by the bound Editor' }
[ordered]@{run=$id; unityExit=0; witness=$witness[0]; logSha256=(Get-FileHash -LiteralPath $log).Hash.ToLowerInvariant()} | ConvertTo-Json

# 单次预导入仅运行本地夹具。独立启动配置不继承在线见证变量，不创建 CLI/MCP 客户端。
# Unity 和包自身的出站隔离由实跑环境提供；这里不修改网络配置。
function Invoke-OfficialPreimport([string]$EditorExecutable, [string]$Project, [string]$RunDirectory,
                                  [hashtable]$EnvironmentDirectories, [string[]]$ImportArguments) {
    $runId=[IO.Path]::GetFileName($RunDirectory)
    if ($RunDirectory -cnotmatch '\AE:/AI/BDTools/M7TestArea/p1-console-sample/[0-9a-f]{32}\z' -or
        $Project -ine "$($RunDirectory.Replace('/','\'))\UnityProject") {
        throw 'Official 预导入只允许本轮 E 盘隔离工程'
    }
    Assert-NoUnexpectedUnity
    Assert-IsolatedProbePath $RunDirectory
    Assert-IsolatedProbePath "$Project/Assets/Editor"
    $source="$PSScriptRoot/fixtures/PreimportWitness.cs"
    Assert-IsolatedProbePath $source -File
    $phase="$RunDirectory/preimport"
    if (Test-Path -LiteralPath $phase) { throw "预导入目录必须是新建的。run=$runId" }
    [void][IO.Directory]::CreateDirectory($phase)
    Assert-IsolatedProbePath $phase
    # 夹具在首次导入前放入，在线重开时保持相同源文件和包；没有自动初始化入口。
    [IO.File]::Copy($source,"$Project/Assets/Editor/PreimportWitness.cs",$false)

    $start=New-IsolatedHostStart $EditorExecutable $Project $RunDirectory
    foreach ($entry in $EnvironmentDirectories.GetEnumerator()) { $start.Environment[$entry.Key]="$RunDirectory/$($entry.Value)" }
    $start.Environment['BDTOOL_OFFICIAL_PREIMPORT_PROJECT']=$Project
    foreach ($arg in @('-batchmode','-nographics','-quit','-projectPath',$Project,'-logFile',"$phase/editor.log",
                       '-upmLogFile',"$phase/upm.log",'-crash-report-folder',"$phase/crash",'-giCustomCacheLocation',"$RunDirectory/gi",
                       '-disable-assembly-updater','-executeMethod','OfficialPreimportWitness.Run') + $ImportArguments) {
        $start.ArgumentList.Add($arg)
    }
    Assert-NoUnexpectedUnity
    $preimportProcess=$null
    $preimportFailure=$null
    $preimportCleanupFailure=$null
    try {
        $preimportProcess=[Diagnostics.Process]::Start($start)
        if (!$preimportProcess.WaitForExit(300000)) { throw "Official 预导入退出超时（300 秒）；不重开。run=$runId" }
        if ($preimportProcess.ExitCode -ne 0) { throw "Official 预导入退出码=$($preimportProcess.ExitCode)；不重开。run=$runId" }
    } catch {
        $preimportFailure=$_
    } finally {
        if ($null -ne $preimportProcess) {
            try {
                try {
                    # 仅终止本次 Start 返回的主进程；未证身份的后代只由归零门禁阻塞。
                    if (!$preimportProcess.HasExited) {
                        $preimportProcess.Kill()
                        if (!$preimportProcess.WaitForExit(10000)) { throw '主进程终止后未在 10 秒内退出' }
                    }
                } finally { $preimportProcess.Dispose() }
            } catch { $preimportCleanupFailure=$_ }
        }
    }
    # 正常退出、非零退出或超时清理后都检查归零；绝不通过清理其他 Unity 实例来通过门禁。
    $preimportProblems=@(
        if ($preimportFailure) { "预导入失败：$($preimportFailure.Exception.Message)" }
        if ($preimportCleanupFailure) { "主进程清理失败：$($preimportCleanupFailure.Exception.Message)" }
    ) -join '；'
    try { Assert-NoUnexpectedUnity } catch {
        $detail = if ($preimportProblems) { " $preimportProblems" } else { '' }
        throw "Official 预导入后全机 Unity 未归零或无法证实归零；不重开。run=$runId。$($_.Exception.Message)$detail"
    }
    if ($preimportProblems) { throw "Official 预导入失败；不重开。run=$runId。$preimportProblems" }
    $witness="$phase/ready"
    if (!(Test-IsolatedDiagnosisEvidenceFile $witness) -or
        [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($witness)) -cne "P1_OFFICIAL_PREIMPORT_OK`n") {
        throw "未见有效的 Official 预导入固定见证；不重开。run=$runId"
    }
    # 确认在线证据在第二次启动之前不存在。若有残留则拒绝，不通过清理伪造阶段隔离。
    if ((Test-IsolatedDiagnosisEvidenceFile "$Project/Temp/b2-events") -or
        (Test-IsolatedDiagnosisEvidenceFile "$Project/Library/Pipeline/.unity-pipeline-port")) {
        throw "Official 预导入留下在线见证或描述符；不重开。run=$runId"
    }
}

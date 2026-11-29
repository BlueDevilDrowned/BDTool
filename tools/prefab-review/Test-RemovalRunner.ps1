#requires -Version 7.6
# 直接调用产品运行器；只创建本次 E 盘合成来源、主机账本和新隔离工程。
[CmdletBinding()]
param([ValidateSet('Positive','Stale','Timeout','Cancel','SourceChanged')][string]$Case='Positive',[string]$ProviderAssembly)
$ErrorActionPreference='Stop'
$root=Join-Path 'E:/AI/BDTools/M7TestArea/m11-7-runner-20261129' ([guid]::NewGuid().ToString('N'))
$source="$root/source"; $owned="$root/owned"; $asset="$source/Assets/target.prefab"
foreach ($dir in "$source/Assets",$owned,"$root/temp") { [void][IO.Directory]::CreateDirectory($dir) }
$env:TEMP="$root/temp"; $env:TMP=$env:TEMP
foreach ($suffix in '', '.meta') { [IO.File]::Copy("$PSScriptRoot/fixture/target.prefab$suffix","$asset$suffix") }
$sha=(Get-FileHash $asset).Hash; $meta=(Get-FileHash "$asset.meta").Hash
if (!$ProviderAssembly) { $ProviderAssembly=(Resolve-Path "$PSScriptRoot/../../src/BDTool.Provider.Local/bin/Release/net10.0/BDTool.Provider.Local.dll").Path }
[void][Reflection.Assembly]::LoadFrom($ProviderAssembly)
$store=[BDTool.Provider.Local.PrefabReview.PrefabReviewReceipts]::new($source,$owned,$null)
$ticket=$store.Preview('Assets/target.prefab','2c74643b8be559f409388f08da147582','2866520659692507341','6267642279656454199','3607925450391752611')
$timeout=if ($Case -eq 'Timeout') { [timespan]::FromMilliseconds(700) } else { [timespan]::FromMinutes(5) }
$runner=[BDTool.Provider.Local.PrefabReview.PrefabRemovalRunner]::new($source,$owned,'D:/Unity文件夹/6000.6.0f1/Editor/Unity.exe','748952e2be083672d36fca166483291a93a064eb898342492b7596723a917eb4',$timeout)
function Get-Runs { @(Get-ChildItem -Directory -LiteralPath $owned | Where-Object Name -Match '^[a-f0-9]{32}$') }
$expectedMeta=$meta
function Change-Meta { [IO.File]::AppendAllText("$asset.meta","`n"); $script:expectedMeta=(Get-FileHash "$asset.meta").Hash; if ($script:expectedMeta -eq $meta) { throw '未改变元数据' } }
if ($Case -eq 'Stale') { Change-Meta }
$cancel=[Threading.CancellationTokenSource]::new()
try {
    $task=$runner.ExecuteAsync($ticket.ReceiptId,$cancel.Token)
    if ($Case -in 'Cancel','SourceChanged') {
        $condition=if ($Case -eq 'Cancel') { 'logs/warm.log' } else { 'evidence/apply.ok' }
        $watch=[Diagnostics.Stopwatch]::StartNew(); $intervened=$false
        while (!$task.IsCompleted -and $watch.Elapsed.TotalMinutes -lt 4) {
            $runs=@(Get-Runs)
            if ($runs.Count -eq 1 -and (Test-Path (Join-Path $runs[0].FullName $condition))) {
                if ($Case -eq 'Cancel') { $cancel.Cancel() } else { Change-Meta }; $intervened=$true; break
            }; Start-Sleep -Milliseconds 40
        }
        if (!$intervened) { $cancel.Cancel(); try { $task.GetAwaiter().GetResult() } catch {}; throw "未到达外部干预时点：$condition" }
    }
    $problem=$null; $result=$null
    try { $result=$task.GetAwaiter().GetResult() } catch { $problem=$_.Exception.GetBaseException() }
} finally { $cancel.Dispose() }
$runs=@(Get-Runs); $run=$null; $phase=$null
if ($Case -eq 'Stale') {
    if ($problem -isnot [IO.InvalidDataException] -or $runs.Count -ne 0) { throw "过期票未在创建运行前拒绝：$problem" }
} else {
    if ($runs.Count -ne 1) { throw "运行目录数错误：$($runs.Count)；$problem" }; $run=$runs[0].FullName
    $e="$run/evidence"
    if ($Case -eq 'Positive') {
        if ($problem) { throw "产品运行器未通过：$problem；$e" }
        $stored=Get-Content -Raw "$e/result.json" | ConvertFrom-Json
        if ($stored.status -cne 'verified-copy' -or $stored.sourceWritten -ne $false -or !$result -or $result.RunDirectory -ne $run -or
            $result.CandidateSha256 -cne $ticket.CandidateSha256 -or (Get-FileHash "$run/UnityProject/Assets/target.prefab").Hash -ne $ticket.CandidateSha256 -or
            (Get-FileHash "$run/UnityProject/Assets/target.prefab.meta").Hash -ne $meta -or (Test-Path "$e/failure.json")) { throw '成功报告与磁盘不符' }
        foreach ($name in 'apply.ok','readback.ok','isolated-only.diff','warm-process.json','apply-process.json','readback-process.json','staged-manifest.json','warm-manifest.json','applied-manifest.json','readback-manifest.json') {
            if (!(Test-Path -LiteralPath "$e/$name" -PathType Leaf)) { throw "缺验证文件：$name" }
        }
        foreach ($stage in 'warm','apply','readback') {
            $proc=Get-Content -Raw "$e/$stage-process.json" | ConvertFrom-Json
            $field="${stage}Pid"
            if ($proc.stage -cne $stage -or $proc.status -cne 'succeeded' -or $proc.pid -le 0 -or $proc.pid -ne $result.$field -or
                $proc.pid -ne $stored.result.$field -or $proc.parentExitConfirmed -ne $true -or $null -eq $proc.exitCode -or $proc.exitCode -ne 0) { throw "进程与结果不符：$stage" }
        }
        & git -C "$run/incoming" apply --check "$e/isolated-only.diff"
        if ($LASTEXITCODE) { throw '输出的差异不能应用到存档前像' }
    } else {
        $failure=Get-Content -Raw "$e/failure.json" | ConvertFrom-Json; $phase=$failure.phase
        $expected=if ($Case -eq 'SourceChanged') {'source-recheck'} else {'warm'}
        if (!$problem -or $phase -cne $expected -or (Test-Path "$e/result.json") -or $failure.retry -ne $false) { throw "失败阶段不符：$phase；$problem" }
        if ($Case -in 'Timeout','Cancel') {
            $isTimeout=$problem -is [TimeoutException]; $isCancel=$problem -is [OperationCanceledException]
            if (($Case -eq 'Timeout' -and !$isTimeout) -or ($Case -eq 'Cancel' -and !$isCancel)) { throw "终止类别不符：$problem" }
            if (!(Test-Path "$e/warm-process.json") -or (Test-Path "$e/apply.ok")) { throw '终止后未保留进程诊断或继续了实写' }
            $proc=Get-Content -Raw "$e/warm-process.json" | ConvertFrom-Json
            $why=if ($isTimeout) { 'timed-out' } else { 'canceled' }
            if ($proc.pid -le 0 -or $proc.status -cne $why -or $proc.stopReason -cne $why -or $proc.parentExitConfirmed -ne $true -or
                $null -eq $proc.exitCode -or (Get-Process -Id $proc.pid -ErrorAction SilentlyContinue) -or (Test-Path "$e/apply-process.json")) { throw "终止后未确认父进程退出：$($proc.pid)" }
        }
        if ($Case -eq 'SourceChanged' -and (!(Test-Path "$e/readback.ok") -or $problem -isnot [IO.InvalidDataException])) { throw '并非回读后的来源变化拒绝' }
        $replayed=$false; try { [void]$store.Confirm($ticket.ReceiptId); $replayed=$true } catch {}
        if ($replayed) { throw '失败后票据仍可投递' }
    }
}
if (@(Get-ChildItem $source -Force -Recurse).Count -ne 3 -or (Get-FileHash $asset).Hash -ne $sha -or
    (Get-FileHash "$asset.meta").Hash -ne $expectedMeta) { throw '合成来源存在未预期的变动' }
[IO.File]::WriteAllText("$root/acceptance.json",(@{case=$Case;status='passed';run=$run;phase=$phase;errorType=if($problem){$problem.GetType().Name}else{$null};candidate=$ticket.CandidateSha256;publicCommand=$false} | ConvertTo-Json))
Write-Output "通过：$root/acceptance.json"

#requires -Version 7.6
# 使用独立路由实例模拟宿主重启；所有来源、临时目录和证据均归本次 E 盘运行所有。
[CmdletBinding()]
param([string]$CompositionAssembly)
$ErrorActionPreference='Stop'
$area=Join-Path 'E:/AI/BDTools/M7TestArea/m11-7-external-review-20261129' ([guid]::NewGuid().ToString('N'))
$source=[IO.Path]::GetFullPath("$area/source"); $owned=[IO.Path]::GetFullPath("$area/owned")
foreach ($dir in "$source/Assets",$owned,"$area/temp") { [void][IO.Directory]::CreateDirectory($dir) }
$env:TEMP="$area/temp"; $env:TMP=$env:TEMP
$asset="$source/Assets/target.prefab"
foreach ($s in '', '.meta') { [IO.File]::Copy("$PSScriptRoot/fixture/target.prefab$s","$asset$s") }
$before=(Get-FileHash $asset).Hash; $meta=(Get-FileHash "$asset.meta").Hash
if (!$CompositionAssembly) { $CompositionAssembly=(Resolve-Path "$PSScriptRoot/../../src/BDTool.Composition/bin/Release/net10.0/BDTool.Composition.dll").Path }
[void][Reflection.Assembly]::LoadFrom($CompositionAssembly)
# 每个请求只传公开输入；绑定的路径和指纹来自独立的测试宿主。
function Invoke-Review($inputText, [Threading.CancellationToken]$token=[Threading.CancellationToken]::None) {
    $route=[BDTool.Composition.PrefabReview.IsolatedPrefabRemovalRoute]::new($source,$owned,'D:/Unity文件夹/6000.6.0f1/Editor/Unity.exe','748952e2be083672d36fca166483291a93a064eb898342492b7596723a917eb4')
    $q=[BDTool.Contracts.Operations.OperationRequest]::new(); $q.OperationId='unity.component.remove'; $q.ProjectPath=$source; $q.InputJson=$inputText; $q.TimeoutSeconds=240
    $ctx=[BDTool.Contracts.Gateway.ActivityContext]::new(); $ctx.ActivityId=[guid]::NewGuid().ToString('N'); $ctx.TraceId=$ctx.ActivityId
    $route.ExecuteAsync($q,$ctx,$token).GetAwaiter().GetResult()
}
# 始终按公开返回的审计 ID 反查；禁止把别的调用的产物当成这次成功。
function Read-Audit($res,$phase,$outcomes) {
    $id=$res.Proof.Evidence['reviewAuditId']; $hits=@(Get-ChildItem -LiteralPath "$owned/review-audit" -Recurse -Directory | Where-Object Name -CEQ $id)
    if ($hits.Count -ne 1 -or $res.ChangedAssets.Count -ne 0) { throw '审计编号或来源变更列表不符合协议' }
    $dir=$hits[0].FullName; $start=Get-Content -Raw "$dir/started.json" | ConvertFrom-Json; $end=Get-Content -Raw "$dir/finished.json" | ConvertFrom-Json
    $success=$end.outcome -ceq 'verified-copy'; $expectedCount=if($success){3}else{2}
    if ($start.auditId -cne $id -or $start.status -cne 'started' -or $end.auditId -cne $id -or $end.phase -cne $phase -or $outcomes -cnotcontains $end.outcome -or
        (Test-Path "$dir/isolated-only.diff") -ne $success -or @(Get-ChildItem -LiteralPath $dir -Force).Count -ne $expectedCount) { throw "审计状态不符：$dir" }
    return $end
}
$preview='{"phase":"preview","assetPath":"Assets/target.prefab","guid":"2c74643b8be559f409388f08da147582","rootId":"2866520659692507341","transformId":"6267642279656454199","colliderId":"3607925450391752611"}'
$offer=Invoke-Review $preview; $offerAudit=Read-Audit $offer preview @('previewed')
if ($offer.Status -ne 'Completed' -or !$offer.Data.ReceiptId -or $offer.Data.DiffPath) { throw '预览没有返回仅一次凭据' }
$confirm=@{phase='confirm';receiptId=$offer.Data.ReceiptId} | ConvertTo-Json -Compress
$bad=Invoke-Review '{"phase":"confirm","receiptId":"bad","hostPath":"AUDIT-CANARY"}'; [void](Read-Audit $bad unknown @('rejected'))
$cancel=Invoke-Review $preview ([Threading.CancellationToken]::new($true)); [void](Read-Audit $cancel preview @('canceled'))
if ($bad.Status -ne 'Failed' -or $cancel.Status -ne 'Cancelled') { throw '拒绝或取消信封不符' }
$ok=Invoke-Review $confirm; $finish=Read-Audit $ok confirm @('verified-copy')
$diff=$ok.Data.DiffPath; $run=Join-Path $owned $finish.runId; $report=Get-Content -Raw "$run/evidence/result.json" | ConvertFrom-Json
if ($ok.Status -ne 'Completed' -or $ok.Data.ReceiptId -or $finish.candidateSha256 -cne $offer.Data.CandidateSha256 -or
    (Get-FileHash $diff).Hash -ne $report.diffSha256 -or $finish.diffSha256 -cne $report.diffSha256 -or $report.sourceWritten -ne $false -or
    (Get-FileHash "$run/UnityProject/Assets/target.prefab").Hash -ne $finish.candidateSha256) { throw '成功审计与实际副本或差异不符' }
& git -C "$run/incoming" apply --check $diff
if ($LASTEXITCODE) { throw '审计差异不能应用到原始字节' }
$replay=Invoke-Review $confirm; $replayAudit=Read-Audit $replay confirm @('rejected','failed')
if ($replay.Status -ne 'Failed' -or @(Get-ChildItem $owned -Directory | Where-Object Name -Match '^[a-f0-9]{32}$').Count -ne 1) { throw '重复投递未关闭' }
foreach ($file in Get-ChildItem "$owned/review-audit" -Recurse -Force) {
    $text=$file.FullName; if (!$file.PSIsContainer) { $text += [IO.File]::ReadAllText($file.FullName) }
    if ($text.Contains($offer.Data.ReceiptId) -or $text.Contains('AUDIT-CANARY')) { throw '审计中包含原始请求或凭据' }
}
if (@(Get-ChildItem -Force -Recurse $source).Count -ne 3 -or (Get-FileHash $asset).Hash -ne $before -or (Get-FileHash "$asset.meta").Hash -ne $meta) { throw '来源目录或字节发生变化' }
[IO.File]::WriteAllText("$area/acceptance.json",(@{status='passed';preview=$offerAudit.auditId;confirm=$finish.auditId;replay=$replayAudit.outcome;run=$finish.runId;diffSha256=$finish.diffSha256;prefab=$before;meta=$meta;publicCommand=$false} | ConvertTo-Json))
Write-Output "通过：$area/acceptance.json"

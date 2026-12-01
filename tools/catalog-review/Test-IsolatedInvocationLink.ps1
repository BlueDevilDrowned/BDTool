#requires -Version 7.5
<# 真实 stdio → CLI 按服务端 ID 回读。仅在本轮新建的 E 盘目录使用合成小文件，不接 Editor。 #>
[CmdletBinding()]param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. "$PSScriptRoot/IsolatedEditorDiagnosisChecks.ps1"
. "$PSScriptRoot/IsolatedCliAudit.ps1"

# 不从列表认领记录。两个独立连接重用相同的 JSON-RPC 帧号，但必须返回不同的服务端 ID。
function Invoke-SampleRead([string]$Project,[string]$Leaf,[bool]$Exists,[bool]$AuditFailure) {
    $relative="Assets/$Leaf"
    $call=Invoke-IsolatedPublicOperation mcp $build.mcp 'workspace.read' akio $Project $run @{relativePath=$relative} $hostEnv $guard
    Assert-DiagnosisMcpWire $call.wire (!$Exists)
    $meta=$call.wire['_meta']; $key='bdtool/invocationId'
    if ($meta -isnot [System.Collections.IDictionary] -or $meta.Count -ne 1 -or
        $meta[$key] -isnot [string] -or $meta[$key] -cnotmatch '\A[0-9a-f]{32}\z' -or !$ids.Add($meta[$key])) { throw '响应缺少唯一的服务端关联 ID 或含额外元数据' }
    $r=$call.result
    if ($Exists) {
        if ($r.status -cne 'completed' -or $r.errors.Count -or $r.data.content -cne 'synthetic' -or $r.data.relativePath -cne $relative) { throw '未返回预期的本地文件' }
    } elseif ($r.status -cne 'failed' -or $r.errors.Count -ne 1 -or $r.errors[0].code -cne 'NOT_FOUND') { throw '缺文件错误不符' }
    if ($AuditFailure) {
        if ($r.warnings.Count -ne 1 -or $r.warnings[0].code -cne 'ACTIVITY_WRITE_FAILED') { throw '写失败未报告唯一预期警告' }
    } elseif ($r.warnings.Count) { throw '普通读取出现警告' }
    @{id=$meta[$key]; relative=$relative; result=$r}
}

$area='E:\AI\BDTools\M7TestArea'; Assert-IsolatedProbePath $area
$build=Get-DiagnosisBuild
$run=(New-Item -ItemType Directory -Path (Join-Path $area ('invocation-link-'+[guid]::NewGuid().ToString('N')))).FullName
Write-Output "隔离案例：$run"
$hostEnv=@{BDTOOL_UNITY_CLI_PATH=(Join-Path $run 'absent-unity-cli.exe')}
$ids=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$project=Join-Path $run 'normal'; $noAudit=Join-Path $run 'no-audit'
foreach ($root in $project,$noAudit) {
    $assets=(New-Item -ItemType Directory -Path "$root/Assets").FullName; Assert-IsolatedProbePath $assets
    [IO.File]::WriteAllText("$assets/sample.txt",'synthetic')
}
$guard={ Assert-IsolatedProbePath $project; Assert-IsolatedProbePath $noAudit; if (Test-Path -LiteralPath $hostEnv.BDTOOL_UNITY_CLI_PATH) { throw '禁止 Editor 路由' } }
$before=@(Get-ProjectInventory $project)
$reads=@((Invoke-SampleRead $project 'sample.txt' $true $false),(Invoke-SampleRead $project 'absent.txt' $false $false))
foreach ($row in $reads) {
    $record=Invoke-IsolatedCliAudit $build.cli $project $run $hostEnv $guard @('show',$row.id)
    if ($record.activityId -cne $row.id -or $record.traceId -cne $row.id -or $record.operationId -cne 'workspace.read' -or
        $record.source -cne 'mcp' -or $record.providerId -cne 'local' -or $record.status -cne $row.result.status -or
        (Read-JsonObject $record.input.previewJson).relativePath -cne $row.relative) { throw 'CLI 按响应 ID 回读串线' }
    Assert-DiagnosisAuditOutput $record $row.result
}
if ((Get-DiagnosisActivities $project).Count -ne 2 -or (Compare-Object $before @(Get-ProjectInventory $project))) { throw '审计数量或持久文件不符' }
# 用新工程里的普通文件占住审计目录，不破坏正例记录；即便业务成功且返回 ID，也可能无记录可读。
$state=(New-Item -ItemType Directory -Path "$noAudit/.bdtool/state").FullName; Assert-IsolatedProbePath $state
[IO.File]::WriteAllText("$state/activity",'fixture')
$failedAudit=Invoke-SampleRead $noAudit 'sample.txt' $true $true
$missing=Invoke-IsolatedCliAudit $build.cli $noAudit $run $hostEnv $guard @('show',$failedAudit.id) 2
if ($missing.status -cne 'failed' -or $missing.errors.Count -ne 1 -or $missing.errors[0].code -cne 'NOT_FOUND' -or
    $missing.errors[0].details.activityId -cne $failedAudit.id) { throw '审计写失败不应产生可回读记录' }
if ((Get-DiagnosisBuild).sha256 -cne $build.sha256) { throw '两宿主构建已改变' }
[ordered]@{buildSha256=$build.sha256;sharedAssemblies=$build.shared;operation='workspace.read';source='mcp';provider='local';distinctIds=$ids.Count;
    readbacks=@($reads | ForEach-Object { @{invocationId=$_.id;status=$_.result.status;matched=$true} });
    failedAudit=@{invocationId=$failedAudit.id;businessStatus='completed';warning='ACTIVITY_WRITE_FAILED';showExit=2;code='NOT_FOUND'};
    persistentFilesUnchanged=$true;editorUsed=$false} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath "$run/receipt.json" -Encoding utf8NoBOM
Write-Output '通过：两个同名调用按返回 ID 定位；另一调用成功但审计写失败，该 ID 没有历史记录。'

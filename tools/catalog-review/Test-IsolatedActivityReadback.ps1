#requires -Version 7.5
<# 单独验证本机项目的历史审计。不构建、不访问 Editor；正文仅用合成明文，不验证任意文本脱敏。 #>
[CmdletBinding()]param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. "$PSScriptRoot/IsolatedEditorDiagnosisChecks.ps1"

# 没有满足契约就终止，错误只包含固定标签，不输出历史载荷。
function Confirm-Check([bool]$OK, [string]$Label) { if (!$OK) { throw "验收失败：$Label" } }

# 不借用业务路由回查，避免验收工具本身制造 Activity；子进程输出只在内存解析。
function Read-CliAudit([string[]]$Arguments, [int]$ExpectedExit=0) {
    & $guard
    $si=New-IsolatedHostStart $dotnet $project $run $hostEnv
    $si.RedirectStandardOutput=$true; $si.RedirectStandardError=$true
    foreach ($v in (@($cli,'activity')+$Arguments+@('--project',$project,'--json'))) { $si.ArgumentList.Add($v) }
    $proc=[Diagnostics.Process]::Start($si)
    try {
        $stdout=$proc.StandardOutput.ReadToEndAsync(); $stderr=$proc.StandardError.ReadToEndAsync()
        Confirm-Check ($proc.WaitForExit(60000) -and $proc.ExitCode -eq $ExpectedExit) "activity $($Arguments[0]) 退出码"
        $null=$stderr.GetAwaiter().GetResult(); Read-JsonObject ($stdout.GetAwaiter().GetResult())
    } finally { if (!$proc.HasExited) { $proc.Kill(); [void]$proc.WaitForExit(5000) }; $proc.Dispose() }
}

# 以 ID 差集而非列表次序认领调用；损坏列表、重复 ID 或非终态一律不通过。
function Get-AuditIndex([int]$Expected) {
    $page=Read-CliAudit @('list'); $index=@{}
    Confirm-Check ($page.count -eq $Expected -and $page.items -is [array] -and $page.items.Length -eq $Expected -and
        $page.warnings.Length -eq 0 -and $page.unreadableFiles.Length -eq 0) '列表大小或警告'
    foreach ($s in $page.items) { Confirm-Check ($s.activityId -cmatch '^[a-f0-9]{32}$') 'Activity ID 格式'; $index.Add($s.activityId,$s) }; $index
}

# 基于历史引用校验全文件，而非对前缀、文件名或 ArtifactId 作完整性判断。
# 路径仅由固定的 fixture 根和已验证的规范引用生成，不接受任意用户路径。
function Measure-Reference([string]$Root,$Ref) {
    $parent=Join-Path $Root '.bdtool/artifacts'; Assert-IsolatedProbePath $parent
    Confirm-Check ($Ref.relativePath -cmatch '^\.bdtool/artifacts/[0-9a-f]{32}-output\.json\z') '非法外置引用'
    $file=Join-Path $Root $Ref.relativePath
    if (!(Test-Path -LiteralPath $file)) { return 'missing' }
    Assert-IsolatedProbePath $file -File
    if ((Get-Item -LiteralPath $file).Length -ne $Ref.sizeBytes) { return 'length-mismatch' }
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $file).Hash -ine $Ref.sha256) { return 'sha-mismatch' }; 'match'
}

# 只在新建的镜像目录制造反例；先确认相同引用和拷贝匹配，再在独占句柄内改一字节。
function Test-CopiedReference($Ref) {
    $copyRoot=Join-Path $run 'counterexample'; $parent=Join-Path $copyRoot '.bdtool/artifacts'
    $null=New-Item -ItemType Directory -Path $parent; Assert-IsolatedProbePath $parent
    Confirm-Check ((Measure-Reference $copyRoot $Ref) -ceq 'missing') '缺失反例'
    $original=Join-Path $project $Ref.relativePath; Assert-IsolatedProbePath $original -File
    $copy=Join-Path $copyRoot $Ref.relativePath; [IO.File]::Copy($original,$copy,$false)
    Confirm-Check ((Measure-Reference $copyRoot $Ref) -ceq 'match') '副本基线'
    Assert-IsolatedProbePath $copy -File
    $stream=[IO.File]::Open($copy,'Open','ReadWrite','None')
    try { $b=$stream.ReadByte(); Confirm-Check ($b -ge 0) '空副本'; $stream.Position=0; $stream.WriteByte($b -bxor 1) } finally { $stream.Dispose() }
    Confirm-Check ((Measure-Reference $copyRoot $Ref) -ceq 'sha-mismatch' -and (Measure-Reference $project $Ref) -ceq 'match') '同长变化或原件完整性'
}

$root=[IO.Path]::GetFullPath("$PSScriptRoot/../.."); $area='E:\AI\BDTools\M7TestArea'
Assert-IsolatedProbePath $root # 允许在 E 盘测试区的独立检出复跑，不把分支目录名当成构建证明。
$build=Get-DiagnosisBuild; $cli=$build.cli; $mcp=$build.mcp
$dotnet=(Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
Assert-IsolatedProbePath $area
$run=(New-Item -ItemType Directory -Path (Join-Path $area ('activity-readback-'+[guid]::NewGuid().ToString('N')))).FullName
Write-Output "隔离案例：$run"
$project=(New-Item -ItemType Directory -Path (Join-Path $run 'project')).FullName
$assets=(New-Item -ItemType Directory -Path (Join-Path $project 'Assets')).FullName
# 显式缺失的本轮路径会让 Akio 不参与装配；包括不接受 Provider 参数的 activity export，均不回退到默认发现。
$noEditor=Join-Path $run 'absent-unity-cli.exe'
$hostEnv=@{BDTOOL_UNITY_CLI_PATH=$noEditor}
$guard={ Assert-IsolatedProbePath $project; Assert-IsolatedProbePath $assets; Confirm-Check (!(Test-Path -LiteralPath $noEditor)) '预期无 Editor 工具' }
& $guard
$text='p1-synthetic-line;' * 4800 # ASCII 超过 64 KiB，低于 workspace.read 限额；绝不使用真实正文。
[IO.File]::WriteAllText((Join-Path $assets 'sample.txt'),$text)
$prior=Get-AuditIndex 0; $rows=@(); $artifact=$null
foreach ($source in 'cli','mcp') {
    $ok=$source -ceq 'cli'; $dll=if ($ok){$cli}else{$mcp}; $leaf=if($ok){'sample.txt'}else{'missing.txt'}
    $status=if($ok){'completed'}else{'failed'}; $code=if($ok){0}else{2}; $err=if($ok){''}else{'NOT_FOUND'}
    $path="Assets/$leaf"; $call=Invoke-IsolatedPublicOperation $source $dll 'workspace.read' 'akio' $project $run @{relativePath=$path} $hostEnv $guard
    $r=$call.result; Confirm-Check ($call.exit -eq 0 -and $r.status -ceq $status -and $r.warnings.Length -eq 0) "$source 即时响应"
    if ($ok) { Confirm-Check ($r.errors.Length -eq 0 -and $r.data.relativePath -ceq $path -and $r.data.content -ceq $text) 'CLI 合成输入输出' }
    else { Confirm-Check ($call.wire.isError -is [bool] -and $call.wire.isError -and $r.errors.Length -eq 1 -and $r.errors[0].code -ceq $err) 'MCP 错误信封' }
    $idx=Get-AuditIndex ($prior.Count+1); $new=@($idx.Keys | Where-Object { !$prior.ContainsKey($_) })
    Confirm-Check ($new.Length -eq 1) '非唯一新增 ID'; $id=$new[0]; $s=$idx[$id]; $d=Read-CliAudit @('show',$id)
    foreach ($x in $s,$d) { Confirm-Check ($x.activityId -ceq $id -and $x.operationId -ceq 'workspace.read' -and $x.source -ceq $source -and $x.providerId -ceq 'local' -and $x.status -ceq $status -and $x.finishedAt) "$source list/show" }
    Confirm-Check ($d.traceId -ceq $id -and $d.exitCode -eq $code -and $s.errorCode -ceq $err -and $s.hasArtifacts -eq $ok -and
        (Read-JsonObject $d.input.previewJson).relativePath -ceq $path) "$source 关联/退出状态"
    if ($ok) {
        Confirm-Check ($null -eq $d.error) '成功却有错误'; $artifact=$d.output.artifact; $preview=Read-JsonObject $d.output.previewJson
        Confirm-Check ($artifact.relativePath -ceq ".bdtool/artifacts/$id-output.json" -and $artifact.sha256 -match '^[a-f0-9]{64}$' -and $artifact.sizeBytes -gt 65536 -and
            $preview.'$artifact' -ceq 'required' -and $preview.kind -ceq 'output' -and $preview.bytes -eq $artifact.sizeBytes -and $preview.sha256 -ieq $artifact.sha256) '历史外置摘要与引用'
        Confirm-Check ((Measure-Reference $project $artifact) -ceq 'match') '历史完整字节'
        $saved=Read-JsonObject ([IO.File]::ReadAllText((Join-Path $project $artifact.relativePath)))
        Confirm-Check ($saved.status -ceq $status -and $saved.data.content -ceq $text -and $saved.data.relativePath -ceq $path -and $saved.data.sha256 -ceq $r.data.sha256) '外置文件不是本次合成响应'
    } else { Confirm-Check ($d.error.code -ceq $err -and $d.error.stage -ceq $r.errors[0].stage -and $null -eq $d.output.artifact) '失败详情' }
    $rows+=@{activityId=$id;traceId=$d.traceId;source=$source;status=$status;exitCode=$code;errorCode=$err}; $prior=$idx
}
Test-CopiedReference $artifact
# export 只证计数、不导出详情；所有回查之后再次按集合检查，不能因回查新增业务记录。
$out=Join-Path $run 'aggregate.json'; $report=Read-CliAudit @('export','--output',$out); Assert-IsolatedProbePath $out -File
$disk=Read-JsonObject ([IO.File]::ReadAllText($out))
foreach ($v in $report,$disk) { Confirm-Check (!(Compare-Object @('schemaVersion','recordCount','countsByStatus','countsBySource','failedCount') @($v.Keys)) -and $v.recordCount -eq 2 -and $v.failedCount -eq 1 -and $v.countsByStatus.completed -eq 1 -and $v.countsByStatus.failed -eq 1 -and $v.countsBySource.cli -eq 1 -and $v.countsBySource.mcp -eq 1) '聚合计数' }
$final=Get-AuditIndex 2; Confirm-Check (!(Compare-Object @($prior.Keys) @($final.Keys))) '回查自增'
Confirm-Check ((Get-DiagnosisBuild).sha256 -ceq $build.sha256) '验收期间宿主变化'
[ordered]@{buildSha256=$build.sha256;sharedAssemblies=$build.shared;operation='workspace.read';activities=$rows;artifactBytes=$artifact.sizeBytes;artifactSha256=$artifact.sha256;original='match';copyMissing='missing';copySameLengthChange='sha-mismatch';finalRecords=2;scope='本地审计字节，不是业务 Proof 或业务正文脱敏测试'} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $run 'receipt.json') -Encoding utf8NoBOM
Write-Output '通过：两次业务调用、两条历史记录；完整字节匹配，两个副本反例符合预期。'

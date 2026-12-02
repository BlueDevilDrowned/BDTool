#requires -Version 7.5
# 内部验收工具：只接受历史隔离样本，不接受调用方提供的工程路径。
[CmdletBinding()]
param([ValidateSet('Positive','UnknownField')][string]$Case = 'Positive', [string]$ProviderAssembly)
$ErrorActionPreference = 'Stop'
$testArea = 'E:/AI/BDTools/M7TestArea'
$owned = Join-Path $testArea 'm11-7-review-batch-20261129'
$sample = Join-Path $PSScriptRoot 'fixture/target.prefab'
$repo = (Get-Item $PSScriptRoot).Parent.Parent.FullName
$unity = 'D:/Unity文件夹/6000.6.0f1/Editor/Unity.exe'
$prefabSha = '93A8CD5FE119EA337F15CFEFA69D03A887382DA7301891EA462F4FD05CA3CAAC'
$metaSha = '4F4AE1E159E1C74538F0601ADBA20D10BC0FB6D780EC6AF1A2743A267F2F8D07'
$src = [IO.File]::ReadAllBytes($sample)
$meta = [IO.File]::ReadAllBytes("$sample.meta")
if ((Get-FileHash $sample).Hash -ne $prefabSha -or (Get-FileHash "$sample.meta").Hash -ne $metaSha) { throw '历史隔离样本不符' }
if ($Case -eq 'UnknownField') {
    $text = [Text.Encoding]::UTF8.GetString($src).Replace('  m_Layer: 0', '  unexpectedReference: {fileID: 1, guid: 11111111111111111111111111111111, type: 3}')
    $src = [Text.Encoding]::UTF8.GetBytes($text)
    $changed = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($src))
    if ($changed -eq $prefabSha) { throw '负例未构造' }; $prefabSha = $changed
}
[void][IO.Directory]::CreateDirectory($owned)
if (!$ProviderAssembly) { $ProviderAssembly = Join-Path $repo 'src/BDTool.Provider.Local/bin/Release/net10.0/BDTool.Provider.Local.dll' }
[void][Reflection.Assembly]::LoadFrom($ProviderAssembly)
# 独立的合成来源，不把审查工作区放在其内部或祖先，也不访问用户的 Unity 项目。
$sourceProject = Join-Path $testArea ('m11-7-review-source-fixtures/' + [guid]::NewGuid().ToString('N'))
$sourceAssets = Join-Path $sourceProject 'Assets'
[void](New-Item -ItemType Directory -Path $sourceAssets -Force)
$sourcePrefab = Join-Path $sourceAssets 'target.prefab'
foreach ($member in @(@($sourcePrefab,$src),@("$sourcePrefab.meta",$meta))) {
    $out = [IO.File]::Open($member[0],[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $out.Write($member[1],0,$member[1].Length) } finally { $out.Dispose() }
}
$snapshot = [BDTool.Provider.Local.PrefabReview.PrefabReviewSource]::Read($sourceProject,'Assets/target.prefab')
$snapshot.RequireUnchanged($prefabSha,$metaSha)
# 本机验收装置预置固定安装指纹；不能对请求传入的 exe 现算摘要后直接信任。
$editor = [BDTool.Provider.Local.PrefabReview.PrefabReviewEditor]::Bind($sourceProject,$owned,$unity,'748952e2be083672d36fca166483291a93a064eb898342492b7596723a917eb4')
$preview = $null
if ($Case -eq 'Positive') {
    # 预览在独立宿主进程退出后，当前宿主只能用收到的不透明票据确认，不能传回自报摘要。
    $previewCommand = {
        $ErrorActionPreference = 'Stop'
        [void][Reflection.Assembly]::LoadFrom($args[0])
        $hostStore = [BDTool.Provider.Local.PrefabReview.PrefabReviewReceipts]::new($args[1],$args[2],$null)
        $p = $hostStore.Preview('Assets/target.prefab','2c74643b8be559f409388f08da147582','2866520659692507341','6267642279656454199','3607925450391752611')
        @{pid=$PID;id=$p.ReceiptId;candidate=$p.CandidateSha256;summary=$p.Summary} | ConvertTo-Json -Compress
    }
    $json = & (Join-Path $PSHOME 'pwsh.exe') -NoLogo -NoProfile -NonInteractive -CommandWithArgs $previewCommand.ToString() $ProviderAssembly $sourceProject $owned
    if ($LASTEXITCODE -ne 0) { throw '独立预览进程失败' }
    $preview = $json | ConvertFrom-Json
    if (!$preview.pid -or $preview.pid -eq $PID -or $preview.id -cnotmatch '^[0-9a-f]{64}$') { throw '未取得跨进程票据' }
    $hostStore = [BDTool.Provider.Local.PrefabReview.PrefabReviewReceipts]::new($sourceProject,$owned,$null)
    $snapshot = $hostStore.Confirm($preview.id)
    $rejected = $false
    try { [void]$hostStore.Confirm($preview.id) } catch [IO.IOException] { $rejected = $true }
    if (!$rejected) { throw '已消费票据未拒绝重复投递' }
}
$run = $snapshot.Stage($owned)
$proj = Join-Path $run 'UnityProject'
$evidence = Join-Path $run 'evidence'
$logs = Join-Path $run 'logs'
$tempDir = Join-Path $run 'temp'
foreach ($dir in @($logs,$tempDir)) { [void][IO.Directory]::CreateDirectory($dir) }
# 独立核对发布程序集展开的全部八份文件跟本次审核的源码一致，且没有额外持久文件。
$core = Join-Path $repo 'unity/com.bdtool.ai-core/Editor'
if (@(Get-ChildItem -LiteralPath $proj -File -Force -Recurse).Count -ne 8) { throw '模板文件数量不符' }
foreach ($file in @("$core/UnityCoreException.cs","$core/Services/PrefabRootPatchDiskGuard.cs","$core/Services/PrefabComponentAddDiskGuard.cs","$core/Services/PrefabPatchInputValidation.cs","$PSScriptRoot/Editor/ReviewPrefabAdmission.cs","$PSScriptRoot/Editor/ReviewBatch.cs")) {
    if ((Get-FileHash $file).Hash -ne (Get-FileHash (Join-Path "$proj/Assets/Editor" ([IO.Path]::GetFileName($file)))).Hash) { throw "嵌入工具与源码不符：$file" }
}
foreach ($file in @('Packages/manifest.json','ProjectSettings/ProjectVersion.txt')) {
    if ((Get-FileHash "$PSScriptRoot/$file").Hash -ne (Get-FileHash "$proj/$file").Hash) { throw "嵌入配置不符：$file" }
}
$rootId = '2866520659692507341'
$transformId = '6267642279656454199'
$colliderId = '3607925450391752611'

# 每次从新 Editor 进程取得日志和真实退出码；批处理失败必须落在预期拒绝点。
function Invoke-Editor([string]$label,[string]$method,[string]$refusal = '',[string]$sha = $prefabSha,[string]$id = $colliderId) {
    $info = [Diagnostics.ProcessStartInfo]::new($unity)
    $info.UseShellExecute = $false; $info.CreateNoWindow = $true
    foreach ($arg in @('-batchmode','-nographics','-quit','-projectPath',$proj,'-logFile',"$logs/$label.log")) { $info.ArgumentList.Add($arg) }
    if ($method) { $info.ArgumentList.Add('-executeMethod'); $info.ArgumentList.Add("BDTool.PrefabReview.ReviewBatch.$method") }
    foreach ($kv in @{RUN=$run;PREFAB_SHA=$sha;META_SHA=$metaSha;ROOT_ID=$rootId;TRANSFORM_ID=$transformId;COLLIDER_ID=$id}.GetEnumerator()) { $info.Environment["BDTOOL_REVIEW_$($kv.Key)"] = $kv.Value }
    $info.Environment['TEMP'] = $tempDir; $info.Environment['TMP'] = $tempDir
    $editor.RequireCurrent()
    $process = [Diagnostics.Process]::Start($info)
    try {
        if (!$process.WaitForExit(600000)) { throw "Editor 超时，保留现场；PID=$($process.Id)" }
        $code = $process.ExitCode
        $log = [IO.File]::ReadAllText("$logs/$label.log")
        [IO.File]::WriteAllText("$logs/$label.exit", "$code")
        if ($refusal) {
            if ($code -eq 0 -or !$log.Contains($refusal)) { throw "$label 未在预期边界拒绝，exit=$code" }
        } elseif ($code -ne 0 -or $log -match 'error CS\d+|Scripts have compiler errors') { throw "$label 执行失败，exit=$code" }
    } finally { $process.Dispose() }
}

# Unity 持久输入由 Assets、Packages 和 ProjectSettings 的完整相对路径与 SHA 定义。
function Save-Inventory([string]$label) {
    $items = @(foreach ($dir in 'Assets','Packages','ProjectSettings') {
        foreach ($f in Get-ChildItem -Force -Recurse -File -LiteralPath "$proj/$dir") {
            $path = [IO.Path]::GetRelativePath($proj,$f.FullName).Replace('\','/')
            "$path`t$((Get-FileHash -LiteralPath $f.FullName).Hash)"
        }
    }) | Sort-Object
    [IO.File]::WriteAllLines("$evidence/$label.manifest",[string[]]$items)
    return $items
}

Write-Output "验收目录：$run（$Case）"
Invoke-Editor warm ''
$lock = Get-Content -Raw -LiteralPath "$proj/Packages/packages-lock.json" | ConvertFrom-Json -AsHashtable
if ($lock.dependencies.Count -ne 1 -or $lock.dependencies['com.unity.modules.physics'].source -ne 'builtin' -or $lock.dependencies['com.unity.modules.physics'].version -ne '1.0.0') { throw '已解析包与固定内建包清单不符' }
$baseline = @(Save-Inventory warm)
$target = "$proj/Assets/target.prefab"
function Assert-NoWrite([string]$label) {
    if ((Test-Path $target) -or (Test-Path "$target.meta") -or (Test-Path "$evidence/apply.ok") -or (Test-Path "$evidence/readback.ok") -or
        (Compare-Object $baseline @(Save-Inventory $label))) { throw "$label 拒绝后有持久变动" }
}
if ($Case -eq 'UnknownField') {
    Invoke-Editor unknown Apply '不符合白名单'; Assert-NoWrite unknown
} else {
    Invoke-Editor stale Apply 'incoming 快照摘要不匹配' ('0' * 64); Assert-NoWrite stale
    Invoke-Editor wrongId Apply '不符合白名单' $prefabSha '1'; Assert-NoWrite wrongId
    Invoke-Editor apply Apply
    $applied = @(Save-Inventory applied)
    $changes = @(Compare-Object $baseline $applied)
    if ($changes.Count -ne 2 -or @($changes | Where-Object { $_.SideIndicator -ne '=>' -or $_.InputObject -notmatch '^Assets/target\.prefab(?:\.meta)?\t' }).Count) { throw '实写后持久差异不是新增目标二件套' }
    Invoke-Editor readback ReadBack
    if (Compare-Object $applied @(Save-Inventory readback)) { throw '独立回读产生持久差异' }
    $resultHash = (Get-FileHash $target).Hash
    if ($resultHash -ne $preview.candidate) { throw 'Unity 实际回读候选与先前宿主预览不符' }
    if ((Get-Content -Raw "$evidence/readback.ok") -ne $resultHash -or (Get-FileHash "$target.meta").Hash -ne $metaSha) { throw '回读证据不匹配' }
    $diff = & git --no-pager diff --no-index --no-ext-diff -- "$run/incoming/target.prefab" $target
    if ($LASTEXITCODE -ne 1) { throw '没有可审查差异' }; [IO.File]::WriteAllLines("$evidence/isolated-only.diff",[string[]]$diff)
}
if ((Get-FileHash "$run/incoming/target.prefab").Hash -ne $prefabSha -or (Get-FileHash "$run/incoming/target.prefab.meta").Hash -ne $metaSha -or
    (Get-FileHash $sample).Hash -ne '93A8CD5FE119EA337F15CFEFA69D03A887382DA7301891EA462F4FD05CA3CAAC' -or (Get-FileHash "$sample.meta").Hash -ne $metaSha) { throw '输入或历史样本发生变化' }
$finalSource = [BDTool.Provider.Local.PrefabReview.PrefabReviewSource]::Read($sourceProject,'Assets/target.prefab')
$finalSource.RequireUnchanged($snapshot.PrefabSha256,$snapshot.MetaSha256)
if (@(Get-ChildItem -LiteralPath $sourceProject -Recurse -Force).Count -ne 3) { throw '合成来源出现非预期文件或目录' }
[IO.File]::WriteAllText("$evidence/acceptance.json",(@{case=$Case;status='passed';run=$run;source=$sourceProject;prefabSha256=$prefabSha;metaSha256=$metaSha;previewPid=$preview.pid;confirmPid=$PID;previewCandidate=$preview.candidate;publicCommand=$false} | ConvertTo-Json))
Write-Output "通过：$evidence/acceptance.json"

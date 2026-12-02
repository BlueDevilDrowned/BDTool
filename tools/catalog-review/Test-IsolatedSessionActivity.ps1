#requires -Version 7.5
<# 真实 Windows stdio 会话与同构建 CLI 的 Activity 验收。只使用本轮 E 盘合成工程；不构建、不接 Unity。 #>
[CmdletBinding()]param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/IsolatedEditorDiagnosisChecks.ps1"
. "$PSScriptRoot/SessionActivityWire.ps1"

# 所有断言仅报告固定分支名，不显示业务正文、原始错误或历史记录。
function Confirm-Session([bool]$Ok, [string]$Label) { if (!$Ok) { throw "会话 Activity 验收失败：$Label" } }

# 每次启动和发送前验证测试工程及环境根；Akio 的显式路径必须始终不存在。
function Assert-SessionTarget([string]$Project) {
    Confirm-Session ($allowedProjects.Contains($Project)) '拒绝未登记的测试工程'
    Assert-IsolatedProbePath $Project
    Assert-IsolatedProbePath (Join-Path $Project 'Assets')
    Assert-IsolatedProbePath $tempDir
    Assert-IsolatedProbePath $privateHome
    Confirm-Session (!(Test-Path -LiteralPath $noEditor)) '隔离用 Akio 路径不应存在'
}

# 不排除 .bdtool、缓存或空目录。先拒绝重解析点，再枚举或哈希其子项；不读取其他项目。
function Get-SessionInventory([string]$Project) {
    Assert-SessionTarget $Project
    $inventory = [hashtable]::new([StringComparer]::Ordinal)
    $stack = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $stack.Push([IO.DirectoryInfo]::new($Project))
    while ($stack.Count) {
        foreach ($item in $stack.Pop().EnumerateFileSystemInfos()) {
            Confirm-Session (!(($item.Attributes -band [IO.FileAttributes]::ReparsePoint))) '工程清单存在重解析点'
            $key = [IO.Path]::GetRelativePath($Project, $item.FullName).Replace('\','/')
            if ($item -is [IO.DirectoryInfo]) {
                $inventory.Add($key, 'directory'); $stack.Push($item)
            } else {
                $inventory.Add($key, "file|$($item.Length)|$((Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash)")
            }
        }
    }
    $inventory
}

# 仅对按序排列的相对路径、类型、长度和内容摘要取哈希；不输出路径或业务正文。
function Get-SessionInventoryHash($Inventory) {
    [string[]]$keys = @($Inventory.Keys)
    [Array]::Sort($keys, [StringComparer]::Ordinal)
    $rows = foreach ($key in $keys) { "${key}`t$($Inventory[$key])" }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($rows -join "`n"))
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
}

# 核对完全相同的路径集合与字节，不只比较记录数量或某一个 Prefab/日志文件。
function Assert-SessionInventory($Before, $After, [string]$Label) {
    Confirm-Session ($Before.Count -eq $After.Count) "${Label}：工程目录或文件数量改变"
    foreach ($key in $Before.Keys) {
        Confirm-Session ($After.ContainsKey($key) -and $Before[$key] -ceq $After[$key]) "${Label}：工程路径或内容改变"
    }
}

# 一次业务调用只允许增加一条审计文件及必要父目录。正例必须先从 tool _meta 获得 ID；
# 仅 CLI、context 负例使用文件差集得到拒绝测试的 ID，不能用它们建立授权。
function Get-OnlyNewSessionAudit($Before, $After, [string]$ExpectedId = '') {
    $added = @($After.Keys | Where-Object { !$Before.ContainsKey($_) })
    $files = @($added | Where-Object { $After[$_].StartsWith('file|', [StringComparison]::Ordinal) })
    Confirm-Session ($files.Count -eq 1 -and $files[0] -cmatch '\A\.bdtool/state/activity/[0-9]{8}/[0-9a-f]{32}\.json\z') '业务调用未恰好增加一条原始 Activity'
    $file = $files[0]
    $id = [IO.Path]::GetFileNameWithoutExtension($file)
    Confirm-Session (!$ExpectedId -or $id -ceq $ExpectedId) '新增审计与响应 ID 不符'
    $expected = $Before.Clone()
    foreach ($directory in '.bdtool','.bdtool/state','.bdtool/state/activity',($file.Substring(0, $file.LastIndexOf('/')))) {
        $expected[$directory] = 'directory'
    }
    $expected.Add($file, $After[$file])
    Assert-SessionInventory $expected $After '业务审计写入'
    @{ Path=$file; Id=$id }
}

# 严格验证 Resource 外壳；仅把 JSON text 中的对象当成摘要，不接受 tools/call 的结构替代它。
function Read-SessionResource($Session, [string]$Uri) {
    $result = Get-SessionRpcResult (Invoke-SessionRpc $Session 'resources/read' @{uri=$Uri}) 'resources/read'
    $contents = $result['contents']
    Confirm-Session ($contents -is [array] -and $contents.Count -eq 1 -and $contents[0] -is [System.Collections.IDictionary] -and
        $contents[0]['uri'] -ceq $Uri -and $contents[0]['mimeType'] -ceq 'application/json' -and $contents[0]['text'] -is [string] -and
        !$result.Contains('_meta')) 'Resource 外壳或元数据不符'
    try { Read-JsonObject $contents[0]['text'] } catch { throw 'Resource 正文不是单个有效 JSON 对象' }
}

# 同次调用核对即时业务信封与 CLI show 完整审计；调用编号不能从历史倒推。
function Invoke-SampleWorkspaceRead($Session, [string]$RelativePath, [bool]$Exists) {
    $wire = Get-SessionRpcResult (Invoke-SessionRpc $Session 'tools/call' @{
        name='workspace.read'; arguments=@{relativePath=$RelativePath}
    }) 'workspace.read'
    Assert-DiagnosisMcpWire $wire (!$Exists)
    $invocationId = Get-IsolatedMcpInvocationId $wire
    $result = $wire['structuredContent']
    $status = if ($Exists) { 'completed' } else { 'failed' }
    Confirm-Session ($result['status'] -ceq $status) 'workspace.read 即时状态不符'
    if ($Exists) {
        Confirm-Session ($result['errors'].Count -eq 0 -and $result['data']['relativePath'] -ceq $RelativePath -and
            $result['data']['content'] -ceq $fixtureText) 'workspace.read 合成正文不符'
    } else {
        Confirm-Session ($result['errors'].Count -eq 1 -and $result['errors'][0]['code'] -ceq 'NOT_FOUND') '缺文件未返回稳定业务错误'
    }
    @{ Id=$invocationId; Result=$result; RelativePath=$RelativePath; ExitCode=$(if ($Exists) { 0 } else { 2 }) }
}

# 五键、大小写、值及 JSON 类型均冻结；不允许原始 Activity 字段透传。
function Assert-SessionSummary($Session, $Sample, $History) {
    $uri = "bdtool://activity/$($Sample.Id)"
    $summary = Read-SessionResource $Session $uri
    $keys = @('activityId','operationId','source','status','exitCode')
    Confirm-Session ($summary.Count -eq $keys.Count -and @($summary.Keys | Where-Object { $_ -cnotin $keys }).Count -eq 0) '摘要不是精确的五个 camelCase 字段'
    foreach ($key in $keys) {
        $typeOk = if ($key -ceq 'exitCode') { $summary[$key] -is [long] } else { $summary[$key] -is [string] }
        Confirm-Session ($typeOk -and $summary[$key] -ceq $History[$key]) '摘要字段类型或值与同 ID 的 CLI 记录不符'
    }
    Confirm-Session ($summary['activityId'] -ceq $Sample.Id -and $summary['status'] -ceq $Sample.Result['status'] -and
        $summary['exitCode'] -eq $Sample.ExitCode) '摘要与当前连接即时结果不符'
}

# 未知工具保留既有协议拒绝/业务 NOT_FOUND 两种入口；若返回关联号，也不得据此读资源。
function Assert-SessionNoToolGrant($Session, [string]$Name, [hashtable]$Arguments, [string]$UnissuedId) {
    $uri = "bdtool://activity/$UnissuedId"
    $frame = Invoke-SessionRpc $Session 'tools/call' @{
        name=$Name; arguments=$Arguments; _meta=@{'bdtool/invocationId'=$UnissuedId}
    }
    if ($frame.Contains('error')) {
        Confirm-Session ((Get-SessionRpcError $frame $uri '未公开工具') -eq -32602) '未公开工具协议错误不是 InvalidParams'
    } else {
        $wire = Get-SessionRpcResult $frame '未公开工具'
        Assert-DiagnosisMcpWire $wire $true
        $result = $wire['structuredContent']
        Confirm-Session ($result['status'] -ceq 'failed' -and $result['errors'].Count -eq 1 -and
            $result['errors'][0]['code'] -ceq 'NOT_FOUND' -and $result['changedAssets'].Count -eq 0) '未公开工具未保持业务拒绝'
        if ($wire.Contains('_meta')) {
            $returned = Get-IsolatedMcpInvocationId $wire
            Confirm-Session ($returned -cne $UnissuedId) '服务端回显了客户端自报的编号'
            Assert-SessionResourceError $Session "bdtool://activity/$returned" '未公开工具自身编号'
        }
    }
    Assert-SessionResourceError $Session $uri '未公开工具自报编号'
}

# 同字节长度且仍为合法 JSON 的损坏验证内容校验；删除使用另一条记录，不依赖损坏后的授权策略。
# 原件仅取自已授权调用留下的唯一文件，复原并重验所有项目字节。
function Test-SessionReceiptOriginal($Session, $Sample, $History, [string]$RelativePath, $Before, [switch]$Corrupt) {
    $project = $Session.Project
    $path = Join-Path $project $RelativePath
    Assert-IsolatedProbePath $path -File
    $original = [IO.File]::ReadAllBytes($path)
    $uri = "bdtool://activity/$($Sample.Id)"
    Assert-SessionSummary $Session $Sample $History
    if ($Corrupt) {
        $utf8 = [Text.UTF8Encoding]::new($false, $true)
        $text = $utf8.GetString($original)
        $match = [regex]::Match($text, '"exitCode"\s*:\s*(?<digit>0)(?=\s*[,}])')
        Confirm-Session $match.Success '审计原件缺少可单字节替换的成功退出码'
        $offset = $utf8.GetByteCount($text.Substring(0, $match.Groups['digit'].Index))
        $changed = [byte[]]$original.Clone(); $changed[$offset] = [byte][char]'1'
        $damaged = $Before.Clone()
        $damaged[$RelativePath] = "file|$($original.Length)|$([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($changed)))"
        Confirm-Session ($damaged[$RelativePath] -cne $Before[$RelativePath]) '损坏注入没有改变字节'
        try {
            [IO.File]::WriteAllBytes($path, $changed)
            Assert-SessionInventory $damaged (Get-SessionInventory $project) '损坏注入前置条件'
            Assert-SessionResourceError $Session $uri '已授权原件损坏' -Corrupt
            Assert-SessionInventory $damaged (Get-SessionInventory $project) '回读损坏原件'
        } finally {
            Assert-IsolatedProbePath $path -File
            [IO.File]::WriteAllBytes($path, $original)
        }
        Assert-SessionInventory $Before (Get-SessionInventory $project) '损坏原件复原'
        return
    }
    # 删除是独立反例：先重新证明可读，再在精确原件位置仅删除叶文件，不移除日期目录。
    Assert-IsolatedProbePath $path -File
    [IO.File]::Delete($path)
    try {
        $deleted = $Before.Clone(); $deleted.Remove($RelativePath)
        Assert-SessionInventory $deleted (Get-SessionInventory $project) '删除注入前置条件'
        Assert-SessionResourceError $Session $uri '已授权原件被删除'
        Assert-SessionInventory $deleted (Get-SessionInventory $project) '回读已删除原件'
    } finally {
        Assert-IsolatedProbePath ([IO.Path]::GetDirectoryName($path))
        $stream = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $stream.Write($original, 0, $original.Length) } finally { $stream.Dispose() }
    }
    Assert-SessionInventory $Before (Get-SessionInventory $project) '删除原件复原'
}

Confirm-Session $IsWindows '受限 Activity reader 仅验收 Windows 本地固定卷'
$area = 'E:\AI\BDTools\M7TestArea'
Assert-IsolatedProbePath $area
Assert-IsolatedProbePath ([IO.Path]::GetFullPath("$PSScriptRoot/../.."))
Confirm-Session ([IO.DriveInfo]::new('E').DriveType -eq [IO.DriveType]::Fixed) 'E 盘不是本地固定卷'
$build = Get-DiagnosisBuild
$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$ioTimeout = [TimeSpan]::FromSeconds(30)
$missingCode = @{ Value=$null }
$run = (New-Item -ItemType Directory -Path (Join-Path $area ('session-activity-' + [guid]::NewGuid().ToString('N')))).FullName
Assert-IsolatedProbePath $run
Write-Output "隔离案例：$run"
$project = Join-Path $run 'project'; $noAudit = Join-Path $run 'no-audit'
$tempDir = Join-Path $run 'tmp'; $privateHome = Join-Path $run 'home'
$noEditor = Join-Path $run 'absent-unity-cli.exe'
$allowedProjects = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$fixtureText = 'Synthetic session activity fixture.'
foreach ($folder in $tempDir,$privateHome) { $null = [IO.Directory]::CreateDirectory($folder) }
foreach ($root in $project,$noAudit) {
    $null = $allowedProjects.Add($root)
    $assets = [IO.Directory]::CreateDirectory((Join-Path $root 'Assets')).FullName
    Assert-SessionTarget $root
    [IO.File]::WriteAllText((Join-Path $assets 'sample.txt'), $fixtureText)
}

$a = $null; $b = $null; $failedSession = $null
try {
    $before = Get-SessionInventory $project
    $a = Start-SessionMcp $project
    $b = Start-SessionMcp $project
    Confirm-Session ($a.Process.Id -ne $b.Process.Id -and !$a.Process.HasExited -and !$b.Process.HasExited) '没有两个并存的真实 stdio 宿主'
    foreach ($session in $a,$b) {
        $templates = @(Get-SessionDiscovery $session 'resources/templates/list' 'resourceTemplates')
        Confirm-Session (@($templates | Where-Object { $_['uriTemplate'] -ceq 'bdtool://activity/{invocationId}' }).Count -eq 1) '未唯一发现 Activity URI 模板'
        $resources = @(Get-SessionDiscovery $session 'resources/list' 'resources')
        Confirm-Session ($resources.Count -eq 2 -and $resources.uri -ccontains 'bdtool://catalog/operations' -and
            $resources.uri -ccontains 'bdtool://project/context') '资源清单不是两个固定入口'
        $tools = @(Get-SessionDiscovery $session 'tools/list' 'tools')
        Confirm-Session (@($tools | Where-Object { $_['name'] -ceq 'workspace.read' }).Count -eq 1 -and
            @($tools | Where-Object { $_['name'] -ceq 'unity.component.remove' }).Count -eq 0) '公开工具发现或隔离 remove 路由不符'
    }
    Assert-SessionInventory $before (Get-SessionInventory $project) '双连接发现'

    $pass = Invoke-SampleWorkspaceRead $a 'Assets/sample.txt' $true
    Confirm-Session ($pass.Result['warnings'].Count -eq 0) '正常成功调用出现审计或其他警告'
    $afterPass = Get-SessionInventory $project
    $passFile = Get-OnlyNewSessionAudit $before $afterPass $pass.Id
    $fail = Invoke-SampleWorkspaceRead $a 'Assets/absent.txt' $false
    Confirm-Session ($fail.Result['warnings'].Count -eq 0) '正常业务拒绝出现审计或其他警告'
    $afterFail = Get-SessionInventory $project
    $failFile = Get-OnlyNewSessionAudit $afterPass $afterFail $fail.Id
    Confirm-Session ($pass.Id -cne $fail.Id) '两次业务调用返回同一个编号'
    $historyById = @{}
    foreach ($sample in $pass,$fail) {
        $history = Invoke-SessionCli $project @('activity','show',$sample.Id)
        Confirm-Session ($history['activityId'] -ceq $sample.Id -and $history['traceId'] -ceq $sample.Id -and
            $history['operationId'] -ceq 'workspace.read' -and $history['source'] -ceq 'mcp' -and $history['providerId'] -ceq 'local' -and
            $history['status'] -ceq $sample.Result['status'] -and $history['exitCode'] -eq $sample.ExitCode -and
            (Read-JsonObject $history['input']['previewJson'])['relativePath'] -ceq $sample.RelativePath) 'CLI show 与即时调用身份、输入或终态不符'
        Assert-DiagnosisAuditOutput $history $sample.Result
        $historyById.Add($sample.Id, $history)
        $uri = "bdtool://activity/$($sample.Id)"
        Assert-SessionSummary $a $sample $history
        Assert-SessionResourceError $b $uri '同工程另一并存连接持同编号'
        Assert-SessionSummary $a $sample $history # 跨连接访问被拒不能消费或取消 A 的授权。
    }
    Assert-SessionInventory $afterFail (Get-SessionInventory $project) '重复回读、跨连接拒绝和 CLI show'

    $unknownId = [guid]::NewGuid().ToString('N')
    Assert-SessionResourceError $a "bdtool://activity/$unknownId" '合法形状的未知编号'
    $malformed = @(
        'bdtool://activity/',
        "bdtool://activity/%2e%2e%2f$($pass.Id)",
        "bdtool://activity/$($pass.Id)/extra",
        "bdtool://activity/$($pass.Id)?unexpected=1",
        "bdtool://activity/$($pass.Id)#unexpected",
        ('file:///' + (Join-Path $project 'Assets/sample.txt').Replace('\','/'))
    )
    foreach ($uri in $malformed) { Assert-SessionResourceError $a $uri '非规范或恶意 URI' }
    Assert-SessionInventory $afterFail (Get-SessionInventory $project) '不可见或恶意 URI'

    # context 原本可以写旧审计，但不能为 session activity 授权。差集只提供拒绝比较的编号。
    $context = Read-SessionResource $a 'bdtool://project/context'
    Confirm-Session ($context['status'] -ceq 'completed' -and !$context['data']['editor']['connected']) 'context 未返回预期的离线工程'
    $afterContext = Get-SessionInventory $project
    $contextFile = Get-OnlyNewSessionAudit $afterFail $afterContext
    $contextHistory = Invoke-SessionCli $project @('activity','show',$contextFile.Id)
    Confirm-Session ($contextHistory['activityId'] -ceq $contextFile.Id -and $contextHistory['operationId'] -ceq 'project.context' -and
        $contextHistory['source'] -ceq 'mcp') '未保留 context 资源原有审计'
    Assert-SessionResourceError $a "bdtool://activity/$($contextFile.Id)" 'context 资源审计未签发'
    Assert-SessionInventory $afterContext (Get-SessionInventory $project) 'context 审计回读拒绝'

    # 真正存在、同工程且正文有效的 CLI Activity 仍未由连接签发；不能从磁盘重新认领。
    $cliResult = Invoke-SessionCli $project @('run','workspace.read','--editor-provider','akio','--input-json','{"relativePath":"Assets/sample.txt"}')
    Confirm-Session ($cliResult['status'] -ceq 'completed' -and $cliResult['data']['content'] -ceq $fixtureText) 'CLI 未生成预期的业务结果'
    $afterCli = Get-SessionInventory $project
    $cliFile = Get-OnlyNewSessionAudit $afterContext $afterCli
    $cliHistory = Invoke-SessionCli $project @('activity','show',$cliFile.Id)
    Confirm-Session ($cliHistory['activityId'] -ceq $cliFile.Id -and $cliHistory['source'] -ceq 'cli' -and
        $cliHistory['operationId'] -ceq 'workspace.read' -and $cliHistory['status'] -ceq 'completed') '未找到有效的非会话历史对照'
    Assert-SessionResourceError $a "bdtool://activity/$($cliFile.Id)" 'CLI 原件存在但未签发'
    # 未注册操作仍沿用 Gateway 的失败审计；隔离 remove 则不走通用审计路由。
    # 目录中的 context 既可作为工具也可作为资源；两条路径均保留审计，但均不签票。
    $contextTool = Get-SessionRpcResult (Invoke-SessionRpc $a 'tools/call' @{name='project.context'; arguments=@{}}) 'context 工具'
    $contextId = Get-IsolatedMcpInvocationId $contextTool
    $afterContextTool = Get-SessionInventory $project
    $null = Get-OnlyNewSessionAudit $afterCli $afterContextTool $contextId
    Assert-SessionResourceError $a "bdtool://activity/$contextId" 'context 工具未签发'
    Assert-SessionInventory $afterContextTool (Get-SessionInventory $project) 'context 工具回读拒绝'
    $beforeUnknown = $afterContextTool
    Assert-SessionNoToolGrant $a 'workspace.session-activity-unregistered' @{} $cliFile.Id
    $afterUnknown = Get-SessionInventory $project
    $unknownFile = Get-OnlyNewSessionAudit $beforeUnknown $afterUnknown
    $unknownHistory = Invoke-SessionCli $project @('activity','show',$unknownFile.Id)
    Confirm-Session ($unknownHistory['operationId'] -ceq 'workspace.session-activity-unregistered' -and $unknownHistory['source'] -ceq 'mcp' -and $unknownHistory['status'] -ceq 'failed') '未保留未知调用的失败审计'
    Assert-SessionResourceError $a "bdtool://activity/$($unknownFile.Id)" '未知工具已落盘但未签发'
    $beforeRemove = $afterUnknown
    Assert-SessionNoToolGrant $a 'unity.component.remove' @{receiptId=$cliFile.Id} $cliFile.Id
    Assert-SessionInventory $beforeRemove (Get-SessionInventory $project) '无绑定的隔离 remove'
    # 未注册工具也留下失败审计，两个负例及退出必须恢复至此已核验的清单。
    Test-SessionReceiptOriginal $a $pass $historyById[$pass.Id] $passFile.Path $afterUnknown -Corrupt

    Test-SessionReceiptOriginal $a $fail $historyById[$fail.Id] $failFile.Path $afterUnknown
    Assert-SessionInventory $afterUnknown (Get-SessionInventory $project) '正常工程最终清单'
    $listed = @(Get-SessionDiscovery $a 'resources/list' 'resources')
    Confirm-Session ($listed.Count -eq 2 -and $listed.uri -ccontains 'bdtool://catalog/operations' -and
        $listed.uri -ccontains 'bdtool://project/context') '签发后资源清单暴露了历史'
    Complete-SessionMcp $b
    Complete-SessionMcp $a
    Assert-SessionInventory $afterUnknown (Get-SessionInventory $project) '双宿主退出后正常工程清单'

    # 仅继承合成工程工作目录，不等于显式绑定；退出也不能把读权移交给新的 stdio 连接。
    $unbound = Start-SessionMcp $project -Unbound
    try {
        $templates = @(Get-SessionDiscovery $unbound 'resources/templates/list' 'resourceTemplates')
        Confirm-Session ($templates.Count -eq 0) '未绑定连接仍发布了模板'
        Assert-SessionResourceError $unbound "bdtool://activity/$($pass.Id)" '退出后未绑定的新连接'
        Complete-SessionMcp $unbound
    } finally { Stop-SessionHost $unbound.Process }
    Assert-SessionInventory $afterUnknown (Get-SessionInventory $project) '未绑定宿主退出'

    # 单独工程用普通文件挡住 Activity 目录，不移动正常工程的审计，也不会触发 Unity。
    $state = [IO.Directory]::CreateDirectory((Join-Path $noAudit '.bdtool/state')).FullName
    Assert-IsolatedProbePath $state
    [IO.File]::WriteAllText((Join-Path $state 'activity'), 'synthetic write blocker')
    $blocked = Get-SessionInventory $noAudit
    $failedSession = Start-SessionMcp $noAudit
    $writeFail = Invoke-SampleWorkspaceRead $failedSession 'Assets/sample.txt' $true
    Confirm-Session ($writeFail.Result['warnings'].Count -eq 1 -and
        $writeFail.Result['warnings'][0]['code'] -ceq 'ACTIVITY_WRITE_FAILED') '写失败没有保留业务结果并报告稳定警告'
    Assert-SessionResourceError $failedSession "bdtool://activity/$($writeFail.Id)" '审计写失败仍有编号但不能读'
    $missing = Invoke-SessionCli $noAudit @('activity','show',$writeFail.Id) 2
    Confirm-Session ($missing['status'] -ceq 'failed' -and $missing['errors'].Count -eq 1 -and
        $missing['errors'][0]['code'] -ceq 'NOT_FOUND') 'CLI 未确认写失败编号无记录'
    Complete-SessionMcp $failedSession
    Assert-SessionInventory $blocked (Get-SessionInventory $noAudit) '审计写失败宿主退出后的工程清单'
} finally {
    try { if ($null -ne $failedSession) { Stop-SessionHost $failedSession.Process } }
    finally {
        try { if ($null -ne $b) { Stop-SessionHost $b.Process } }
        finally { if ($null -ne $a) { Stop-SessionHost $a.Process } }
    }
}
Confirm-Session ((Get-DiagnosisBuild).sha256 -ceq $build.sha256) '起止 CLI/MCP 同构建指纹不一致'
$receipt = [ordered]@{
    buildSha256=$build.sha256; sharedAssemblies=$build.shared; protocol='2025-11-25'
    template='bdtool://activity/{invocationId}'; simultaneousStdioHosts=2; missingError=$missingCode.Value; corruptError=-32603
    sameConnection='success+failure; at least twice each'; mcpToolActivities=2; contextActivities=2; unknownToolActivities=1; cliActivities=1
    initialManifest=(Get-SessionInventoryHash $before); beforeReadbackManifest=(Get-SessionInventoryHash $afterUnknown)
    finalManifest=(Get-SessionInventoryHash (Get-SessionInventory $project)); readbackFileChanges=0; originalRestored=$true; auditWriteFailureVerified=$true; editorUsed=$false
} | ConvertTo-Json -Compress
[IO.File]::WriteAllText((Join-Path $run 'receipt.json'), $receipt)
Write-Output $receipt

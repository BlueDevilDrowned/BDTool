#requires -Version 7.6
<#
.SYNOPSIS
    公共入口跨进程验收：unity.component.remove 的 CLI 与 MCP 双向票据流。
.DESCRIPTION
    在 M7TestArea 下为每次运行新建目录，复制 tools/prefab-review/fixture 的合成来源，
    不读取也不写入任何真实项目。顺序为：
      1. 未配置与部分配置时，CLI 目录、MCP tools/list 与 CLI describe 均不得暴露该操作；
      2. 四项宿主配置齐全且项目一致时，CLI 目录与 MCP tools/list 必须同时出现该操作；
      3. 只有双方同时出现才执行真实双向流程（CLI preview -> 新 MCP confirm，
         MCP preview -> 新 CLI confirm），并断言无效票据、已消费票据重放、
         来源字节未变、隔离运行证据、账本 .used 标记与 stderr 不含票据。
    任一宿主进程的 stdout/stderr、票据值或完整响应都不打印；只输出步骤名、布尔值和状态。
.PARAMETER Build
    先用 dotnet build 构建 CLI 与 MCP（Release 默认），再使用构建产物。
.PARAMETER EvidenceDirectory
    证据目录；默认是本轮运行目录下的 evidence，验收记录固定为运行目录下 acceptance.json。
.NOTES
    本脚本只做验收，不修改生产源码、catalog 或工作树。禁用默认依赖：未加 -Build 时使用
    指定或默认的既有 Release 产物。运行前后都不会提交或推送任何内容。
#>
[CmdletBinding()]
param(
    [string]$RepositoryRoot,
    [string]$CliDll,
    [string]$McpDll,
    [string]$Configuration = 'Release',
    [switch]$Build,
    [string]$AreaRoot = 'E:/AI/BDTools/M7TestArea',
    [string]$EvidenceDirectory,
    [string]$EditorPath = 'D:/Unity文件夹/6000.6.0f1/Editor/Unity.exe',
    [string]$EditorSha256 = '748952e2be083672d36fca166483291a93a064eb898342492b7596723a917eb4',
    [int]$TimeoutSeconds = 1800,
    [int]$ListTimeoutSeconds = 120
)

$ErrorActionPreference = 'Stop'

if (!$RepositoryRoot) { $RepositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path }
$RepositoryRoot = [IO.Path]::GetFullPath($RepositoryRoot)
if (!(Test-Path -LiteralPath (Join-Path $RepositoryRoot 'src/BDTool.Cli/BDTool.Cli.csproj'))) {
    throw "RepositoryRoot 不是 BDTool 仓库：$RepositoryRoot"
}
if (!$CliDll) { $CliDll = Join-Path $RepositoryRoot "src/BDTool.Cli/bin/$Configuration/net10.0/bdtool.dll" }
if (!$McpDll) { $McpDll = Join-Path $RepositoryRoot "src/BDTool.Mcp/bin/$Configuration/net10.0/bdtool-mcp.dll" }
$CliDll = [IO.Path]::GetFullPath($CliDll)
$McpDll = [IO.Path]::GetFullPath($McpDll)
$EditorPath = [IO.Path]::GetFullPath($EditorPath)

if ($Build) {
    foreach ($project in 'src/BDTool.Cli/BDTool.Cli.csproj', 'src/BDTool.Mcp/BDTool.Mcp.csproj') {
        & dotnet build (Join-Path $RepositoryRoot $project) -c $Configuration --nologo -v minimal
        if ($LASTEXITCODE -ne 0) { throw "源码构建失败：$project（退出码 $LASTEXITCODE）" }
    }
    Write-Output '源码构建：成功'
}

foreach ($artifact in $CliDll, $McpDll) {
    if (!(Test-Path -LiteralPath $artifact -PathType Leaf)) { throw "缺少 CLI/MCP 产物：$artifact" }
}
if (!(Test-Path -LiteralPath $EditorPath -PathType Leaf)) { throw "缺少 Editor：$EditorPath" }
if ($EditorSha256 -notmatch '^[0-9a-fA-F]{64}$') { throw 'EditorSha256 必须是 64 位十六进制。' }

$stamp = [DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssZ')
$area = Join-Path ([IO.Path]::GetFullPath($AreaRoot)) ("m11-public-removal-$stamp-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
$project = [IO.Path]::GetFullPath((Join-Path $area 'source'))
$owned = [IO.Path]::GetFullPath((Join-Path $area 'owned'))
$tempDir = [IO.Path]::GetFullPath((Join-Path $area 'temp'))
if (!$EvidenceDirectory) { $EvidenceDirectory = Join-Path $area 'evidence' }
$EvidenceDirectory = [IO.Path]::GetFullPath($EvidenceDirectory)
foreach ($dir in (Join-Path $project 'Assets'), $owned, $tempDir, $EvidenceDirectory) {
    [void][IO.Directory]::CreateDirectory($dir)
}

# 只复制既有 fixture；先核对 fixture 仍对应本脚本写死的身份，避免夹具漂移被误报为通过。
$fixture = Join-Path $PSScriptRoot 'fixture'
foreach ($leaf in 'target.prefab', 'target.prefab.meta') {
    $from = Join-Path $fixture $leaf
    if (!(Test-Path -LiteralPath $from -PathType Leaf)) { throw "缺少 fixture：$from" }
    [IO.File]::Copy($from, (Join-Path $project "Assets/$leaf"))
}
$assetPath = Join-Path $project 'Assets/target.prefab'
$metaPath = "$assetPath.meta"
$fixtureText = [IO.File]::ReadAllText($assetPath)
$fixtureMeta = [IO.File]::ReadAllText($metaPath)
$fixtureGuid = '2c74643b8be559f409388f08da147582'
if (!$fixtureText.Contains('2866520659692507341') -or !$fixtureText.Contains('6267642279656454199') -or
    !$fixtureText.Contains('3607925450391752611') -or !$fixtureMeta.Contains($fixtureGuid)) {
    throw 'fixture 身份与脚本预期不一致，请先核对夹具。'
}

$script:RepositoryRoot = $RepositoryRoot
$script:CliDll = $CliDll
$script:McpDll = $McpDll
$script:AreaDir = [IO.Path]::GetFullPath($area)
$script:Project = $project
$script:Owned = $owned
$script:TempDir = $tempDir
$script:EvidenceDir = $EvidenceDirectory
$script:EditorPath = $EditorPath
$script:EditorSha256 = $EditorSha256.ToLowerInvariant()
$script:ToolTimeout = [Math]::Max(60, $TimeoutSeconds)
$script:ListTimeout = [Math]::Max(30, $ListTimeoutSeconds)
$script:PrefabSha = (Get-FileHash -LiteralPath $assetPath -Algorithm SHA256).Hash.ToLowerInvariant()
$script:MetaSha = (Get-FileHash -LiteralPath $metaPath -Algorithm SHA256).Hash.ToLowerInvariant()

# 票据只保存在内存中，用于格式校验与泄漏扫描；绝不写入控制台或验收记录。
$script:IssuedReceipts = [System.Collections.Generic.List[string]]::new()
$script:SecretInputFiles = [System.Collections.Generic.List[string]]::new()
$script:ChildStderr = [System.Collections.Generic.List[object]]::new()
$script:BindingVariables = @(
    'BDTOOL_PREFAB_REVIEW_PROJECT',
    'BDTOOL_PREFAB_REVIEW_ROOT',
    'BDTOOL_PREFAB_REVIEW_EDITOR',
    'BDTOOL_PREFAB_REVIEW_EDITOR_SHA256'
)
$script:Evidence = [ordered]@{
    schemaVersion = 1
    startedAt = [DateTimeOffset]::UtcNow.ToString('o')
    area = $script:AreaDir
    project = $script:Project
    owned = $script:Owned
    cli = [ordered]@{ path = $CliDll; sha256 = (Get-FileHash -LiteralPath $CliDll -Algorithm SHA256).Hash.ToLowerInvariant() }
    mcp = [ordered]@{ path = $McpDll; sha256 = (Get-FileHash -LiteralPath $McpDll -Algorithm SHA256).Hash.ToLowerInvariant() }
    editor = [ordered]@{ path = $EditorPath; sha256 = $script:EditorSha256 }
    discovery = [ordered]@{}
    flows = [ordered]@{}
    ledger = [ordered]@{}
    reviewAudit = [ordered]@{}
    source = [ordered]@{ prefabSha256 = $script:PrefabSha; metaSha256 = $script:MetaSha }
}
function Write-Step {
    param([string]$Name, [System.Collections.IDictionary]$Values)
    $parts = foreach ($key in $Values.Keys) { "$key=$($Values[$key])" }
    # 步骤日志不得混入 Invoke-Acceptance 返回的唯一结果对象。
    Write-Information ("步骤 {0}：{1}" -f $Name, ($parts -join '  ')) -InformationAction Continue
}

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if (!$Condition) { throw "断言失败：$Message" }
}

function Get-Sha256([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

# 子进程环境每次先剔除四个绑定变量：默认关闭与部分配置都不能借用父进程残留状态。
function Set-ChildEnvironment {
    param([Diagnostics.ProcessStartInfo]$Info, [hashtable]$Values)
    foreach ($name in $script:BindingVariables) { [void]$Info.Environment.Remove($name) }
    $Info.Environment['TEMP'] = $script:TempDir
    $Info.Environment['TMP'] = $script:TempDir
    if ($Values) {
        foreach ($key in $Values.Keys) { $Info.Environment[$key] = [string]$Values[$key] }
    }
}

function New-ProcessInfo([string]$Dll, [string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $info.StandardErrorEncoding = [Text.UTF8Encoding]::new($false)
    $info.ArgumentList.Add($Dll)
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    return $info
}

# 同步 CLI JSON 调用：输出与错误并发读取，超时后整棵树终止；stderr 只入内存做泄漏扫描。
function Invoke-CliJson {
    param([string]$Name, [string[]]$Arguments, [hashtable]$Environment, [int]$TimeLimitSeconds)
    $info = New-ProcessInfo $script:CliDll $Arguments
    Set-ChildEnvironment $info $Environment
    $process = [Diagnostics.Process]::Start($info)
    try {
        $outTask = $process.StandardOutput.ReadToEndAsync()
        $errTask = $process.StandardError.ReadToEndAsync()
        $finished = $process.WaitForExit([Math]::Max(1, $TimeLimitSeconds) * 1000)
        if (!$finished) {
            try { $process.Kill($true) } catch { }
            [void]$process.WaitForExit(5000)
        }
        $stdout = $outTask.GetAwaiter().GetResult()
        $stderr = $errTask.GetAwaiter().GetResult()
        $exitCode = if ($finished) { $process.ExitCode } else { -1 }
    }
    finally { $process.Dispose() }
    [void]$script:ChildStderr.Add([pscustomobject]@{ Name = $Name; Text = $stderr })
    $json = $null
    if (![string]::IsNullOrWhiteSpace($stdout)) {
        try { $json = $stdout | ConvertFrom-Json } catch { $json = $null }
    }
    return [pscustomobject]@{ Name = $Name; Exit = $exitCode; TimedOut = !$finished; Json = $json }
}

# 真实票据不进入命令行（避免被其他进程从命令行读出）：写入本轮 E 盘私有临时文件，调用后按精确路径删除。
function Invoke-CliSecretInput {
    param([string]$Name, [string]$InputJson, [hashtable]$Environment, [int]$TimeLimitSeconds)
    $inputPath = Join-Path $script:TempDir ("confirm-" + [guid]::NewGuid().ToString('N') + ".json")
    $inputPath = [IO.Path]::GetFullPath($inputPath)
    Assert-True ([string]::Equals([IO.Path]::GetDirectoryName($inputPath), $script:TempDir, [StringComparison]::OrdinalIgnoreCase)) `
        '私有 --input 文件不在本轮 E 盘临时目录'
    [void]$script:SecretInputFiles.Add($inputPath)
    try {
        [IO.File]::WriteAllText($inputPath, $InputJson, [Text.UTF8Encoding]::new($false))
        return Invoke-CliJson -Name $Name `
            -Arguments @('run', 'unity.component.remove', '--project', $script:Project, '--input', $inputPath) `
            -Environment $Environment -TimeLimitSeconds $TimeLimitSeconds
    }
    finally {
        if (Test-Path -LiteralPath $inputPath -PathType Leaf) { Remove-Item -LiteralPath $inputPath -Force }
    }
}

function Get-SourceSnapshot {
    $files = @(
        Get-ChildItem -LiteralPath $script:Project -Recurse -File -Force | Sort-Object FullName | ForEach-Object {
            [ordered]@{
                path = [IO.Path]::GetRelativePath($script:Project, $_.FullName).Replace('\', '/')
                sha256 = Get-Sha256 $_.FullName
            }
        }
    )
    [pscustomobject]@{
        DirectoryCount = @(Get-ChildItem -LiteralPath $script:Project -Recurse -Force -Directory).Count
        Files = $files
    }
}

function Assert-SnapshotUnchanged {
    param($Before, $After, [string]$Label)
    Assert-True ($After.DirectoryCount -eq $Before.DirectoryCount) "$Label 来源目录数量变化"
    Assert-True ($After.Files.Count -eq $Before.Files.Count) "$Label 来源文件数量变化"
    for ($index = 0; $index -lt $Before.Files.Count; $index++) {
        Assert-True ($After.Files[$index].path -ceq $Before.Files[$index].path) "$Label 来源文件集合变化"
        Assert-True ($After.Files[$index].sha256 -ceq $Before.Files[$index].sha256) `
            "$Label 来源字节变化：$($Before.Files[$index].path)"
    }
}

function Assert-SecretInputsRemoved([string]$Label) {
    $remaining = @($script:SecretInputFiles | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
    Assert-True ($remaining.Count -eq 0) "$Label 仍有 $($remaining.Count) 个私有 --input 文件未清理"
}

# 票据只允许存在于内存和一次性账本记录中；审计目录的路径名、文件名和文件内容都要扫描，
# 但证据只记录条目数与文件数，绝不把命中位置或票据本身写入输出。
function Assert-AuditReceiptFree([string]$Label) {
    $auditRoot = Join-Path $script:Owned 'review-audit'
    Assert-True (Test-Path -LiteralPath $auditRoot -PathType Container) "$Label 缺少 review-audit 目录"
    $entries = @(Get-ChildItem -LiteralPath $auditRoot -Recurse -Force)
    $filesRead = 0
    $leaks = 0
    foreach ($entry in $entries) {
        $surface = $entry.FullName
        if (!$entry.PSIsContainer) {
            $filesRead++
            try { $surface += "`n" + [IO.File]::ReadAllText($entry.FullName) }
            catch { throw "$Label 无法读取 review-audit 文件" }
        }
        foreach ($receipt in $script:IssuedReceipts) {
            if ($surface.Contains($receipt, [StringComparison]::OrdinalIgnoreCase)) {
                $leaks++
                break
            }
        }
    }
    Assert-True ($leaks -eq 0) "$Label review-audit 的目录名、文件名或内容含已签发票据"
    $script:Evidence.reviewAudit = [ordered]@{ entries = $entries.Count; filesRead = $filesRead; receiptLeak = $false }
}

function Get-LedgerState {
    $ledger = Join-Path $script:Owned 'removal-receipts-v1'
    $entries = @(Get-ChildItem -LiteralPath $ledger -File -Force -ErrorAction SilentlyContinue)
    [pscustomobject]@{
        Ready = @($entries | Where-Object { $_.Name -clike '*.ready' }).Count
        Used = @($entries | Where-Object { $_.Name -clike '*.used' }).Count
    }
}

function Get-RunDirectories {
    @(Get-ChildItem -LiteralPath $script:Owned -Directory -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -cmatch '^[0-9a-f]{32}$' } | Sort-Object Name |
        ForEach-Object { $_.FullName })
}

function Assert-Ledger([int]$Ready, [int]$Used, [string]$Label) {
    $state = Get-LedgerState
    Assert-True ($state.Ready -eq $Ready) "$Label 账本 .ready 数量为 $($state.Ready)，预期 $Ready"
    Assert-True ($state.Used -eq $Used) "$Label 账本 .used 数量为 $($state.Used)，预期 $Used"
    $script:Evidence.ledger[$Label] = [ordered]@{ ready = $state.Ready; used = $state.Used }
    return $state
}

function Assert-RunCount([int]$Expected, [string]$Label) {
    $runs = @(Get-RunDirectories)
    Assert-True ($runs.Count -eq $Expected) "$Label 隔离运行目录为 $($runs.Count)，预期 $Expected"
    Write-Output -NoEnumerate $runs
}

function Test-OwnedPath([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    $prefix = $script:Owned.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    $full.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)
}
function Assert-PreviewEnvelope($Json, [string]$Label) {
    Assert-True ($null -ne $Json) "$Label 没有可解析的 JSON 结果"
    Assert-True ($Json.status -ceq 'completed') "$Label status=$($Json.status)"
    Assert-True ($Json.data.phase -ceq 'preview') "$Label phase 不是 preview"
    $receipt = [string]$Json.data.receiptId
    Assert-True ($receipt -cmatch '^[0-9a-f]{64}$') "$Label 票据不是 64 位小写十六进制"
    Assert-True ([string]::IsNullOrEmpty([string]$Json.data.diffPath)) "$Label 预览不应返回差异路径"
    $candidate = [string]$Json.data.candidateSha256
    Assert-True ($candidate -cmatch '^[0-9a-f]{64}$') "$Label 预览候选摘要格式无效"
    [void]$script:IssuedReceipts.Add($receipt)
    return [pscustomobject]@{ Receipt = $receipt; Candidate = $candidate }
}

function Assert-RunEvidence {
    param([string]$RunDirectory, [string]$Candidate, [string]$DiffPath, [string]$Label)
    $reportPath = Join-Path $RunDirectory 'evidence/result.json'
    Assert-True (Test-Path -LiteralPath $reportPath -PathType Leaf) "$Label 隔离运行缺少 evidence/result.json"
    $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
    Assert-True ($report.status -ceq 'verified-copy') "$Label 运行报告状态不是 verified-copy"
    Assert-True ([string]$report.result.candidateSha256 -ceq $Candidate) "$Label 运行候选与公共返回不一致"
    Assert-True ([string]::Equals([string]$report.result.runDirectory, $RunDirectory, [StringComparison]::OrdinalIgnoreCase)) `
        "$Label 运行目录与证据不符"
    Assert-True ($report.sourceWritten -eq $false) "$Label 运行报告声称回写来源"
    Assert-True ([string]$report.prefabSha256 -ceq $script:PrefabSha) "$Label 运行快照 prefab 摘要不符"
    Assert-True ([string]$report.metaSha256 -ceq $script:MetaSha) "$Label 运行快照 meta 摘要不符"
    Assert-True ([string]$report.diffSha256 -ceq (Get-Sha256 $DiffPath)) "$Label 差异摘要与文件不符"
}

function Assert-ConfirmEnvelope {
    param($Json, [string]$Label, [string[]]$PreviousRuns, [string]$ExpectedCandidate)
    Assert-True ($null -ne $Json) "$Label 没有可解析的 JSON 结果"
    Assert-True ($Json.status -ceq 'completed') "$Label status=$($Json.status)"
    Assert-True ($Json.data.phase -ceq 'confirm') "$Label phase 不是 confirm"
    Assert-True ([string]::IsNullOrEmpty([string]$Json.data.receiptId)) "$Label 确认结果不应再返回票据"
    $diff = [string]$Json.data.diffPath
    Assert-True (![string]::IsNullOrEmpty($diff)) "$Label 确认结果缺少差异路径"
    Assert-True (Test-Path -LiteralPath $diff -PathType Leaf) "$Label 差异文件不存在"
    Assert-True (Test-OwnedPath $diff) "$Label 差异不在审查根内"
    $candidate = [string]$Json.data.candidateSha256
    Assert-True ($candidate -ceq $ExpectedCandidate) "$Label 确认候选与预览候选不一致（跨进程账本未生效）"
    Assert-True (![string]::IsNullOrEmpty([string]$Json.data.auditId)) "$Label 缺少审计编号"
    $runs = Assert-RunCount ($PreviousRuns.Count + 1) $Label
    # 两次快照均为完整路径字符串，不是 DirectoryInfo。
    $created = @($runs | Where-Object { $PreviousRuns -notcontains $_ })
    Assert-True ($created.Count -eq 1) "$Label 未产生唯一隔离运行目录"
    Assert-RunEvidence -RunDirectory $created[0] -Candidate $candidate -DiffPath $diff -Label $Label
    return [pscustomobject]@{ Diff = $diff; Run = $created[0]; Candidate = $candidate; Audit = [string]$Json.data.auditId }
}

function Assert-Declined($Json, [string]$Label, [string[]]$AllowedCodes) {
    Assert-True ($null -ne $Json) "$Label 没有可解析的 JSON 结果"
    Assert-True ($Json.status -cne 'completed') "$Label 意外完成了应被拒绝的请求"
    $code = if (@($Json.errors).Count -gt 0) { [string]$Json.errors[0].code } else { '' }
    Assert-True ($AllowedCodes -contains $code) "$Label 拒绝代码为 '$code'，预期 $($AllowedCodes -join '/')"
}

# 读取一个与请求编号匹配的 JSON-RPC 帧；通知帧直接跳过，EOF 或超时立即失败。
function Read-McpFrame {
    param($Reader, [int]$Id, [datetime]$Deadline, [string]$Phase)
    while ($true) {
        $task = $Reader.ReadLineAsync()
        while (!$task.IsCompleted) {
            if ([datetime]::UtcNow -ge $Deadline) { throw "MCP 响应超时：$Phase" }
            Start-Sleep -Milliseconds 25
        }
        $line = $task.GetAwaiter().GetResult()
        if ($null -eq $line) { throw "MCP 进程提前结束：$Phase" }
        $line = $line.Trim()
        if ($line.Length -eq 0) { continue }
        $frame = $null
        try { $frame = $line | ConvertFrom-Json } catch { $frame = $null }
        if ($null -eq $frame) { throw "MCP 协议帧不是 JSON：$Phase" }
        if ($null -eq $frame.id -or [string]$frame.id -cne [string]$Id) { continue }
        # 保留原始帧给结果校验：structuredContent 必须按 JSON 节点与文本块逐值比较，
        # 不能先经 ConvertTo-Json 往返再比较，否则数值或空值形状可能被 PowerShell 改写。
        $null = $frame | Add-Member -NotePropertyName '__bdtoolRawJson' -NotePropertyValue $line -Force
        return $frame
    }
}

# 一次 MCP 会话只做 initialize、initialized 和一个请求；确认使用全新进程，复现真实宿主边界。
function Invoke-McpRequest {
    param([string]$Name, [string]$Method, [hashtable]$Arguments, [hashtable]$Environment, [int]$TimeLimitSeconds)
    # MCP 只传 --project：隔离导出树不支持 --editor-provider，默认 provider 即可用。
    $info = New-ProcessInfo $script:McpDll @('--project', $script:Project)
    Set-ChildEnvironment $info $Environment
    $process = [Diagnostics.Process]::Start($info)
    $errTask = $process.StandardError.ReadToEndAsync()
    $frame = $null
    $rpcError = $null
    $failure = $null
    try {
        $deadline = [datetime]::UtcNow.AddSeconds([Math]::Max(1, $TimeLimitSeconds))
        $writer = $process.StandardInput
        $reader = $process.StandardOutput
        $writer.AutoFlush = $true
        $initialize = [ordered]@{
            jsonrpc = '2.0'
            id = 1
            method = 'initialize'
            params = [ordered]@{
                protocolVersion = '2025-06-18'
                capabilities = [ordered]@{}
                clientInfo = [ordered]@{ name = 'bdtool-public-removal-acceptance'; version = '1.0.0' }
            }
        }
        $writer.WriteLine(($initialize | ConvertTo-Json -Compress -Depth 8))
        $initFrame = Read-McpFrame -Reader $reader -Id 1 -Deadline $deadline -Phase "initialize/$Name"
        if ($null -ne $initFrame.error) { throw "MCP initialize 返回错误：$Name" }
        $initialized = [ordered]@{ jsonrpc = '2.0'; method = 'notifications/initialized'; params = [ordered]@{} }
        $writer.WriteLine(($initialized | ConvertTo-Json -Compress -Depth 4))
        $request = [ordered]@{ jsonrpc = '2.0'; id = 2; method = $Method }
        if ($null -ne $Arguments) { $request['params'] = $Arguments }
        $writer.WriteLine(($request | ConvertTo-Json -Compress -Depth 12))
        $frame = Read-McpFrame -Reader $reader -Id 2 -Deadline $deadline -Phase $Name
        if ($null -ne $frame.error) { $rpcError = $frame.error }
    }
    catch { $failure = $_.Exception.GetType().Name + ':' + $_.Exception.Message }
    finally {
        try { $process.StandardInput.Close() } catch { }
        if (!$process.WaitForExit(5000)) {
            try { $process.Kill($true) } catch { }
            [void]$process.WaitForExit(5000)
        }
        $stderr = $errTask.GetAwaiter().GetResult()
        [void]$script:ChildStderr.Add([pscustomobject]@{ Name = $Name; Text = $stderr })
        $process.Dispose()
    }
    if ($failure) { throw "MCP 会话失败（$Name）：$failure" }
    return [pscustomobject]@{
        Name = $Name
        Result = $frame.result
        RpcError = $rpcError
        RawJson = if ($null -ne $frame) { [string]$frame.__bdtoolRawJson } else { $null }
    }
}

function Assert-McpSuccess($Response, [string]$Label) {
    Assert-True ($null -ne $Response -and $null -ne $Response.Result) "$Label 未返回 MCP 结果"
    # 正常结果在某些 MCP 客户端/版本中省略 isError；只拒绝显式 true 或非布尔值。
    $isError = $Response.Result.isError
    Assert-True ($null -eq $isError -or $isError -eq $false) "$Label isError 不是 false/缺省"
}

function Get-McpOperationJson($Response, [string]$Label) {
    Assert-True ($null -ne $Response) "$Label 未返回 MCP 结果"
    Assert-True ($null -eq $Response.RpcError) "$Label 返回 JSON-RPC 错误"
    Assert-True ($null -ne $Response.Result) "$Label 缺少 result"
    Assert-True (![string]::IsNullOrWhiteSpace([string]$Response.RawJson)) "$Label 缺少原始 JSON-RPC 帧"

    $root = $null
    try { $root = [System.Text.Json.Nodes.JsonNode]::Parse([string]$Response.RawJson) } catch { $root = $null }
    Assert-True ($null -ne $root) "$Label 原始 JSON-RPC 帧无法解析"
    $resultNode = $root['result']
    Assert-True ($null -ne $resultNode -and $resultNode -is [System.Text.Json.Nodes.JsonObject]) "$Label 原始帧缺少 result 对象"

    $structured = $resultNode['structuredContent']
    Assert-True ($null -ne $structured) "$Label 缺少 structuredContent"
    $content = $resultNode['content']
    Assert-True ($null -ne $content -and $content -is [System.Text.Json.Nodes.JsonArray]) "$Label 缺少 content 数组"

    $textBlocks = @()
    foreach ($block in $content.AsArray()) {
        if ($null -eq $block) { continue }
        $type = if ($null -ne $block['type']) { $block['type'].GetValue[string]() } else { '' }
        $text = if ($null -ne $block['text']) { $block['text'].GetValue[string]() } else { '' }
        if ($type -ceq 'text' -and ![string]::IsNullOrWhiteSpace($text)) {
            $textBlocks += [pscustomobject]@{ Text = $text }
        }
    }
    Assert-True ($textBlocks.Count -eq 1) "$Label 文本内容块数量为 $($textBlocks.Count)，预期 1"
    $text = $textBlocks[0].Text

    $textNode = $null
    try { $textNode = [System.Text.Json.Nodes.JsonNode]::Parse($text) } catch { $textNode = $null }
    Assert-True ($null -ne $textNode) "$Label 文本内容不是 JSON"
    Assert-True ([System.Text.Json.Nodes.JsonNode]::DeepEquals($textNode, $structured)) `
        "$Label 文本内容与 structuredContent 不同值"

    $json = $null
    try { $json = $text | ConvertFrom-Json } catch { $json = $null }
    Assert-True ($null -ne $json) "$Label 文本 JSON 无法转为对象"
    return $json
}

function Get-McpToolNames($Response, [string]$Label) {
    Assert-True ($null -ne $Response) "$Label 未返回 MCP 结果"
    Assert-True ($null -eq $Response.RpcError) "$Label 返回 JSON-RPC 错误"
    Assert-True ($null -ne $Response.Result) "$Label 缺少 result"
    $names = @(@($Response.Result.tools) | ForEach-Object { [string]$_.name })
    Write-Output -NoEnumerate $names
}
function Get-CliDiscovery {
    param([hashtable]$Environment, [string]$Label)
    $list = Invoke-CliJson -Name "$Label-cli-list" `
        -Arguments @('operations', 'list', '--project', $script:Project) `
        -Environment $Environment -TimeLimitSeconds $script:ListTimeout
    $found = $false
    if ($null -ne $list.Json -and $list.Json.status -ceq 'completed') {
        $found = @($list.Json.data.operations | Where-Object { [string]$_.id -ceq 'unity.component.remove' }).Count -gt 0
    }
    $describe = Invoke-CliJson -Name "$Label-cli-describe" `
        -Arguments @('operations', 'describe', 'unity.component.remove', '--project', $script:Project) `
        -Environment $Environment -TimeLimitSeconds $script:ListTimeout
    $accepted = $false
    if ($null -ne $describe.Json -and $describe.Json.status -ceq 'completed') {
        $id = [string]$describe.Json.data.operation.id
        $availability = [string]$describe.Json.data.operation.availability
        $accepted = ($id -ceq 'unity.component.remove') -and ($availability -ceq 'available')
    }
    return [pscustomobject]@{
        List = $found
        Describe = $accepted
        ListStatus = if ($null -ne $list.Json) { [string]$list.Json.status } else { 'unparsed' }
        DescribeStatus = if ($null -ne $describe.Json) { [string]$describe.Json.status } else { 'unparsed' }
    }
}

function Get-McpDiscovery {
    param([hashtable]$Environment, [string]$Label)
    $response = Invoke-McpRequest -Name "$Label-mcp-list" -Method 'tools/list' `
        -Arguments ([ordered]@{}) -Environment $Environment -TimeLimitSeconds $script:ListTimeout
    $names = Get-McpToolNames $response "$Label MCP tools/list"
    return [pscustomobject]@{
        List = @($names | Where-Object { $_ -ceq 'unity.component.remove' }).Count -gt 0
        ToolCount = $names.Count
    }
}

# 主验收：默认关闭 -> 部分配置关闭 -> 四项齐全发现 -> 双向真实流程 -> 拒绝/重放/来源/stderr。
function Invoke-Acceptance {
    $previewJson = '{"phase":"preview","assetPath":"Assets/target.prefab",' +
        '"guid":"2c74643b8be559f409388f08da147582","rootId":"2866520659692507341",' +
        '"transformId":"6267642279656454199","colliderId":"3607925450391752611"}'
    $fullEnvironment = @{
        BDTOOL_PREFAB_REVIEW_PROJECT = $script:Project
        BDTOOL_PREFAB_REVIEW_ROOT = $script:Owned
        BDTOOL_PREFAB_REVIEW_EDITOR = $script:EditorPath
        BDTOOL_PREFAB_REVIEW_EDITOR_SHA256 = $script:EditorSha256
    }
    $partialEnvironment = @{
        BDTOOL_PREFAB_REVIEW_PROJECT = $script:Project
        BDTOOL_PREFAB_REVIEW_ROOT = $script:Owned
    }
    $closedCli = Get-CliDiscovery -Environment $null -Label 'closed'
    $closedMcp = Get-McpDiscovery -Environment $null -Label 'closed'
    Assert-True (!$closedCli.List) '未配置时 CLI 目录暴露了 unity.component.remove'
    Assert-True (!$closedCli.Describe) '未配置时 CLI describe 接受了 unity.component.remove'
    Assert-True (!$closedMcp.List) '未配置时 MCP tools/list 暴露了 unity.component.remove'
    $script:Evidence.discovery.closed = [ordered]@{
        cliList = $closedCli.List; cliDescribe = $closedCli.Describe; mcpList = $closedMcp.List
    }
    Write-Step 'closed' ([ordered]@{ cliList = $false; cliDescribe = $false; mcpList = $false })

    $partialCli = Get-CliDiscovery -Environment $partialEnvironment -Label 'partial'
    $partialMcp = Get-McpDiscovery -Environment $partialEnvironment -Label 'partial'
    Assert-True (!$partialCli.List) '部分配置时 CLI 目录暴露了 unity.component.remove'
    Assert-True (!$partialCli.Describe) '部分配置时 CLI describe 接受了 unity.component.remove'
    Assert-True (!$partialMcp.List) '部分配置时 MCP tools/list 暴露了 unity.component.remove'
    $script:Evidence.discovery.partial = [ordered]@{
        cliList = $partialCli.List; cliDescribe = $partialCli.Describe; mcpList = $partialMcp.List
    }
    Write-Step 'partial' ([ordered]@{ cliList = $false; cliDescribe = $false; mcpList = $false })

    $fullCli = Get-CliDiscovery -Environment $fullEnvironment -Label 'full'
    $fullMcp = Get-McpDiscovery -Environment $fullEnvironment -Label 'full'
    $script:Evidence.discovery.full = [ordered]@{
        cliList = $fullCli.List; cliDescribe = $fullCli.Describe; mcpList = $fullMcp.List; mcpToolCount = $fullMcp.ToolCount
    }
    Write-Step 'full' ([ordered]@{ cliList = $fullCli.List; cliDescribe = $fullCli.Describe; mcpList = $fullMcp.List })
    if (!$fullCli.List -and !$fullMcp.List) {
        return [pscustomobject]@{
            Status = 'blocked'
            ExitCode = 3
            Reason = '运行时未发现 unity.component.remove（CLI 目录与 MCP tools/list 均未暴露）；四项配置契约已生效与否不影响本结论。'
        }
    }
    Assert-True ($fullCli.List -and $fullMcp.List) `
        "CLI 与 MCP 暴露不一致（cliList=$($fullCli.List) mcpList=$($fullMcp.List)）"
    Assert-True $fullCli.Describe 'CLI 目录已列出但 describe 未接受该操作'

    # discovery 正常写入项目 .bdtool/state/activity；两阶段验收以 discovery 后的完整来源为基线，
    # 这样既覆盖真实宿主留下的普通 Activity，也验证 remove 流程自身不改来源或新增审计文件。
    $baseline = Get-SourceSnapshot
    $script:Evidence.source.directoryCount = $baseline.DirectoryCount
    $script:Evidence.source.files = @($baseline.Files)
    $runsBefore = Assert-RunCount 0 '起始'
    [void](Assert-Ledger 0 0 '起始')
    $cliPreview = Invoke-CliJson -Name 'flowA-cli-preview' `
        -Arguments @('run', 'unity.component.remove', '--project', $script:Project, '--input-json', $previewJson) `
        -Environment $fullEnvironment -TimeLimitSeconds $script:ToolTimeout
    $offerA = Assert-PreviewEnvelope $cliPreview.Json 'flowA CLI 预览'
    [void](Assert-Ledger 1 0 'flowA-preview')
    [void](Assert-RunCount 0 'flowA-preview')
    Write-Step 'flowA-preview' ([ordered]@{ transport = 'cli'; receiptFormat = 'ok' })

    $mcpConfirm = Invoke-McpRequest -Name 'flowA-mcp-confirm' -Method 'tools/call' -Arguments ([ordered]@{
        name = 'unity.component.remove'
        arguments = [ordered]@{ phase = 'confirm'; receiptId = $offerA.Receipt }
    }) -Environment $fullEnvironment -TimeLimitSeconds $script:ToolTimeout
    $mcpConfirmJson = Get-McpOperationJson $mcpConfirm 'flowA MCP 确认'
    Assert-McpSuccess $mcpConfirm 'flowA MCP 确认'
    $doneA = Assert-ConfirmEnvelope -Json $mcpConfirmJson -Label 'flowA MCP 确认' `
        -PreviousRuns $runsBefore -ExpectedCandidate $offerA.Candidate
    [void](Assert-Ledger 1 1 'flowA-confirm')
    $script:Evidence.flows.cliPreviewMcpConfirm = [ordered]@{
        confirmAuditId = $doneA.Audit
        candidateSha256 = $doneA.Candidate
        runDirectory = $doneA.Run
        diffSha256 = Get-Sha256 $doneA.Diff
    }
    Write-Step 'flowA-confirm' ([ordered]@{ transport = 'mcp'; runs = 1 })
    $runsAfterA = @(Get-RunDirectories)
    $mcpPreview = Invoke-McpRequest -Name 'flowB-mcp-preview' -Method 'tools/call' -Arguments ([ordered]@{
        name = 'unity.component.remove'
        arguments = [ordered]@{
            phase = 'preview'; assetPath = 'Assets/target.prefab'; guid = '2c74643b8be559f409388f08da147582'
            rootId = '2866520659692507341'; transformId = '6267642279656454199'; colliderId = '3607925450391752611'
        }
    }) -Environment $fullEnvironment -TimeLimitSeconds $script:ToolTimeout
    $mcpPreviewJson = Get-McpOperationJson $mcpPreview 'flowB MCP 预览'
    Assert-McpSuccess $mcpPreview 'flowB MCP 预览'
    $offerB = Assert-PreviewEnvelope $mcpPreviewJson 'flowB MCP 预览'
    Assert-True ($offerA.Receipt -cne $offerB.Receipt) '两个预览不应共用一张票据'
    [void](Assert-Ledger 2 1 'flowB-preview')
    [void](Assert-RunCount 1 'flowB-preview')
    Write-Step 'flowB-preview' ([ordered]@{ transport = 'mcp'; receiptFormat = 'ok' })

    $confirmB = '{"phase":"confirm","receiptId":"' + $offerB.Receipt + '"}'
    $cliConfirmB = Invoke-CliSecretInput -Name 'flowB-cli-confirm' -InputJson $confirmB `
        -Environment $fullEnvironment -TimeLimitSeconds $script:ToolTimeout
    $doneB = Assert-ConfirmEnvelope -Json $cliConfirmB.Json -Label 'flowB CLI 确认' `
        -PreviousRuns $runsAfterA -ExpectedCandidate $offerB.Candidate
    [void](Assert-Ledger 2 2 'flowB-confirm')
    $script:Evidence.flows.mcpPreviewCliConfirm = [ordered]@{
        confirmAuditId = $doneB.Audit
        candidateSha256 = $doneB.Candidate
        runDirectory = $doneB.Run
        diffSha256 = Get-Sha256 $doneB.Diff
    }
    Write-Step 'flowB-confirm' ([ordered]@{ transport = 'cli'; runs = 2 })
    [void](Assert-RunCount 2 'flowB-confirm')

    # 无效票据：格式错误在输入边界拒绝，格式合法但不存在在账本拒绝；都不得新增运行或 .used。
    $malformedConfirm = '{"phase":"confirm","receiptId":"not-a-receipt"}'
    $cliMalformed = Invoke-CliJson -Name 'reject-cli-malformed' `
        -Arguments @('run', 'unity.component.remove', '--project', $script:Project, '--input-json', $malformedConfirm) `
        -Environment $fullEnvironment -TimeLimitSeconds $script:ListTimeout
    Assert-Declined -Json $cliMalformed.Json -Label 'CLI 格式无效票据' -AllowedCodes @('INVALID_ARGUMENT')

    $missingReceipt = 'f' * 64
    $missingConfirm = '{"phase":"confirm","receiptId":"' + $missingReceipt + '"}'
    $cliMissing = Invoke-CliJson -Name 'reject-cli-missing' `
        -Arguments @('run', 'unity.component.remove', '--project', $script:Project, '--input-json', $missingConfirm) `
        -Environment $fullEnvironment -TimeLimitSeconds $script:ListTimeout
    Assert-Declined -Json $cliMissing.Json -Label 'CLI 不存在票据' -AllowedCodes @('PRECONDITION_FAILED')

    $mcpMissing = Invoke-McpRequest -Name 'reject-mcp-missing' -Method 'tools/call' -Arguments ([ordered]@{
        name = 'unity.component.remove'
        arguments = [ordered]@{ phase = 'confirm'; receiptId = $missingReceipt }
    }) -Environment $fullEnvironment -TimeLimitSeconds $script:ListTimeout
    $mcpMissingJson = Get-McpOperationJson $mcpMissing 'MCP 不存在票据'
    Assert-True ($mcpMissing.Result.isError -eq $true) 'MCP 不存在票据未标记 isError'
    Assert-Declined -Json $mcpMissingJson -Label 'MCP 不存在票据' -AllowedCodes @('PRECONDITION_FAILED')
    [void](Assert-Ledger 2 2 'rejections')
    [void](Assert-RunCount 2 'rejections')
    Write-Step 'rejections' ([ordered]@{ cliMalformed = 'declined'; cliMissing = 'declined'; mcpMissing = 'declined' })

    # 已消费票据：CLI 与新 MCP 进程都必须失败，且 .used 与隔离运行数量保持不变。
    $confirmA = '{"phase":"confirm","receiptId":"' + $offerA.Receipt + '"}'
    $replayA = Invoke-CliSecretInput -Name 'replay-cli' -InputJson $confirmA `
        -Environment $fullEnvironment -TimeLimitSeconds $script:ListTimeout
    Assert-Declined -Json $replayA.Json -Label 'CLI 重放已消费票据' -AllowedCodes @('EXECUTION_FAILED', 'PRECONDITION_FAILED')

    $replayB = Invoke-McpRequest -Name 'replay-mcp' -Method 'tools/call' -Arguments ([ordered]@{
        name = 'unity.component.remove'
        arguments = [ordered]@{ phase = 'confirm'; receiptId = $offerB.Receipt }
    }) -Environment $fullEnvironment -TimeLimitSeconds $script:ListTimeout
    $replayBJson = Get-McpOperationJson $replayB 'MCP 重放已消费票据'
    Assert-True ($replayB.Result.isError -eq $true) 'MCP 重放未标记 isError'
    Assert-Declined -Json $replayBJson -Label 'MCP 重放已消费票据' -AllowedCodes @('EXECUTION_FAILED', 'PRECONDITION_FAILED')
    [void](Assert-Ledger 2 2 'replays')
    [void](Assert-RunCount 2 'replays')
    Write-Step 'replays' ([ordered]@{ cli = 'declined'; mcp = 'declined'; runs = 2 })

    # 每张已签发凭据都必须有 .ready 与 .used；只检查存在性，不把文件名写入任何输出。
    $ledgerDir = Join-Path $script:Owned 'removal-receipts-v1'
    foreach ($receipt in $script:IssuedReceipts) {
        Assert-True (Test-Path -LiteralPath (Join-Path $ledgerDir "$receipt.ready") -PathType Leaf) `
            '已签发凭据缺少 .ready 记录'
        Assert-True (Test-Path -LiteralPath (Join-Path $ledgerDir "$receipt.used") -PathType Leaf) `
            '已消费凭据缺少 .used 标记'
    }
    Assert-SecretInputsRemoved '结束'
    Assert-AuditReceiptFree '结束'

    # stderr 泄漏扫描：任何子进程的 stderr 出现票据即失败；验收记录只保存长度与布尔值。
    $stderrDetails = @()
    $leakNames = @()
    foreach ($entry in $script:ChildStderr) {
        $leak = $false
        foreach ($receipt in $script:IssuedReceipts) {
            if ($entry.Text.Contains($receipt, [StringComparison]::OrdinalIgnoreCase)) { $leak = $true }
        }
        $stderrDetails += [ordered]@{ name = $entry.Name; length = $entry.Text.Length; receiptLeak = $leak }
        if ($leak) { $leakNames += $entry.Name }
    }
    Assert-True ($leakNames.Count -eq 0) ("票据出现在子进程 stderr：" + ($leakNames -join ','))
    $script:Evidence.stderr = @($stderrDetails)

    $final = Get-SourceSnapshot
    Assert-SnapshotUnchanged -Before $baseline -After $final -Label '结束'
    $script:Evidence.source.final = [ordered]@{ directoryCount = $final.DirectoryCount; files = @($final.Files) }
    Write-Step 'source' ([ordered]@{ sourceUnchanged = $true; auditClean = $true; stderrClean = $true; usedReceipts = 2 })
    return [pscustomobject]@{ Status = 'passed'; ExitCode = 0; Reason = 'CLI/MCP 双向跨进程票据流与安全断言全部通过。' }
}
$outcome = $null
try {
    $outcome = Invoke-Acceptance
}
catch {
    $outcome = [pscustomobject]@{
        Status = 'failed'
        ExitCode = 4
        Reason = $_.Exception.GetType().Name + '：' + $_.Exception.Message
    }
}

# 失败原因若意外带入票据，先整体替换，再写任何持久化内容。
foreach ($receipt in $script:IssuedReceipts) {
    if ($outcome.Reason.Contains($receipt, [StringComparison]::OrdinalIgnoreCase)) {
        $outcome = [pscustomobject]@{
            Status = 'failed'
            ExitCode = 4
            Reason = '失败原因包含票据，已隐藏；请查看子进程退出码与步骤名。'
        }
    }
}

$script:Evidence.finishedAt = [DateTimeOffset]::UtcNow.ToString('o')
$script:Evidence.status = $outcome.Status
$script:Evidence.reason = $outcome.Reason
$acceptancePath = Join-Path $script:AreaDir 'acceptance.json'
$text = ConvertTo-Json -InputObject $script:Evidence -Depth 14
$receiptLeak = $false
foreach ($receipt in $script:IssuedReceipts) {
    if ($text.Contains($receipt, [StringComparison]::OrdinalIgnoreCase)) { $receiptLeak = $true }
}
if ($receiptLeak) {
    $outcome = [pscustomobject]@{
        Status = 'failed'
        ExitCode = 4
        Reason = '验收记录检测到票据，已阻止写入详细证据。'
    }
    $text = ConvertTo-Json -InputObject ([ordered]@{
        schemaVersion = 1; status = 'failed'; reason = $outcome.Reason; area = $script:AreaDir
    }) -Depth 4
}
[IO.File]::WriteAllText($acceptancePath, $text)

# 证据目录保留同一份验收记录与仅含长度/布尔值的 stderr 索引，便于复查而不泄露票据或完整响应。
$evidenceCopy = Join-Path $script:EvidenceDir 'acceptance.json'
if (![string]::Equals($evidenceCopy, $acceptancePath, [StringComparison]::OrdinalIgnoreCase)) {
    [IO.File]::WriteAllText($evidenceCopy, $text)
}
$stderrItems = @()
if ($script:Evidence.Contains('stderr')) { $stderrItems = @($script:Evidence.stderr) }
[IO.File]::WriteAllText((Join-Path $script:EvidenceDir 'stderr-index.json'),
    (ConvertTo-Json -InputObject $stderrItems -Depth 5))

Write-Output "状态：$($outcome.Status)"
Write-Output "原因：$($outcome.Reason)"
Write-Output "运行目录：$($script:AreaDir)"
Write-Output "验收记录：$acceptancePath"
exit ([int]$outcome.ExitCode)

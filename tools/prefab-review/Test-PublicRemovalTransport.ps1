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
.PARAMETER Mode
    Default 保留上述验收；Negative 独立验收到期和来源变化；Expired、SourceChanged 可拆开运行。
    负例不主动执行成功确认，使用现成的 CLI/MCP 产物，且运行与证据目录须位于 M7TestArea。
.PARAMETER ExpiryWaitTimeoutSeconds
    一次自然到期等待的上限，默认 900 秒。只决定脚本等待多久，不修改票据有效期。
.PARAMETER Build
    仅 Default 可用；先用 dotnet build 构建 CLI 与 MCP（Release 默认），再使用构建产物。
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
    [int]$ListTimeoutSeconds = 120,
    [ValidateSet('Default', 'Negative', 'Expired', 'SourceChanged')]
    [string]$Mode = 'Default',
    [ValidateRange(1, 86400)]
    [int]$ExpiryWaitTimeoutSeconds = 900
)

$ErrorActionPreference = 'Stop'

# 限定负例输出根；除检查路径段边界外，还拒绝已存在的重解析祖先，避免通过目录别名写到原始工程。
function Assert-NegativeOutputPath([string]$Path) {
    $root = [IO.Path]::GetFullPath('E:/AI/BDTools/M7TestArea')
    $relative = [IO.Path]::GetRelativePath($root, $Path)
    if ([IO.Path]::IsPathRooted($relative) -or $relative -eq '..' -or $relative.StartsWith('..\')) {
        throw '负例的 AreaRoot 和 EvidenceDirectory 必须位于 E:/AI/BDTools/M7TestArea。'
    }
    for ($dir = [IO.DirectoryInfo]::new($Path); $null -ne $dir; $dir = $dir.Parent) {
        if ([IO.Path]::Exists($dir.FullName) -and
            ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw '负例输出路径不能经过重解析点。'
        }
    }
}

if ($Mode -ne 'Default' -and $Build) { throw '负例模式须使用既有 CLI/MCP 产物，不支持 -Build。' }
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
if ($Mode -ne 'Default') {
    Assert-NegativeOutputPath $area
    Assert-NegativeOutputPath $EvidenceDirectory
    foreach ($name in 'acceptance.json', 'stderr-index.json') {
        if ([IO.Path]::Exists((Join-Path $EvidenceDirectory $name))) { throw '负例证据目录已有同名收据，请使用新目录。' }
    }
}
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
    mode = $Mode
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
        try { $json = $stdout | ConvertFrom-Json -DateKind Offset } catch { $json = $null }
    }
    return [pscustomobject]@{ Name = $Name; Exit = $exitCode; TimedOut = !$finished; Json = $json; RawJson = $stdout }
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

# 比较目录名、文件名和文件字节，目录改名但数量不变也不能被忽略。
function Get-SourceSnapshot {
    $directories = @(Get-ChildItem -LiteralPath $script:Project -Recurse -Force -Directory | Sort-Object FullName |
        ForEach-Object { [IO.Path]::GetRelativePath($script:Project, $_.FullName).Replace('\', '/') })
    $files = @(
        Get-ChildItem -LiteralPath $script:Project -Recurse -File -Force | Sort-Object FullName | ForEach-Object {
            [ordered]@{
                path = [IO.Path]::GetRelativePath($script:Project, $_.FullName).Replace('\', '/')
                sha256 = Get-Sha256 $_.FullName
            }
        }
    )
    [pscustomobject]@{
        DirectoryCount = $directories.Count
        Directories = $directories
        Files = $files
    }
}

# 仅夹具故意变更时可指定一个预期的新摘要；确认调用前后始终逐字节对比，不使用例外。
function Assert-SnapshotUnchanged {
    param($Before, $After, [string]$Label, [string]$ChangedPath, [string]$ChangedSha)
    Assert-True ($After.DirectoryCount -eq $Before.DirectoryCount) "$Label 来源目录数量变化"
    for ($index = 0; $index -lt $Before.DirectoryCount; $index++) {
        Assert-True ($After.Directories[$index] -ceq $Before.Directories[$index]) "$Label 来源目录集合变化"
    }
    Assert-True ($After.Files.Count -eq $Before.Files.Count) "$Label 来源文件数量变化"
    for ($index = 0; $index -lt $Before.Files.Count; $index++) {
        Assert-True ($After.Files[$index].path -ceq $Before.Files[$index].path) "$Label 来源文件集合变化"
        $expected = if ($After.Files[$index].path -ceq $ChangedPath) { $ChangedSha } else { $Before.Files[$index].sha256 }
        Assert-True ($After.Files[$index].sha256 -ceq $expected) `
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
    [void]$script:IssuedReceipts.Add($receipt)
    Assert-True ([string]::IsNullOrEmpty([string]$Json.data.diffPath)) "$Label 预览不应返回差异路径"
    $candidate = [string]$Json.data.candidateSha256
    Assert-True ($candidate -cmatch '^[0-9a-f]{64}$') "$Label 预览候选摘要格式无效"
    return [pscustomobject]@{ Receipt = $receipt; Candidate = $candidate; ExpiresAt = $Json.data.expiresAt }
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
        $exitedCleanly = $process.WaitForExit(5000)
        if (!$exitedCleanly) {
            try { $process.Kill($true) } catch { }
            [void]$process.WaitForExit(5000)
        }
        $stderr = $errTask.GetAwaiter().GetResult()
        $exitCode = if ($exitedCleanly) { $process.ExitCode } else { -1 }
        [void]$script:ChildStderr.Add([pscustomobject]@{ Name = $Name; Text = $stderr })
        $process.Dispose()
    }
    if ($failure) { throw "MCP 会话失败（$Name）：$failure" }
    return [pscustomobject]@{
        Name = $Name
        Exit = $exitCode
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
    try { $json = $text | ConvertFrom-Json -DateKind Offset } catch { $json = $null }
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

# 变化用独立合成资产，避免动到同时等待过期的票据所绑定的任一字节。
function New-ChangedFixture {
    $path = 'Assets/source-changed.prefab'
    $guid = [guid]::NewGuid().ToString('N')
    $destination = Join-Path $script:Project $path
    $encoding = [Text.Encoding]::Latin1
    $meta = $encoding.GetString([IO.File]::ReadAllBytes((Join-Path $script:Project 'Assets/target.prefab.meta')))
    [IO.File]::Copy((Join-Path $script:Project 'Assets/target.prefab'), $destination)
    [IO.File]::WriteAllBytes("$destination.meta", $encoding.GetBytes($meta.Replace($fixtureGuid, $guid)))
    [pscustomobject]@{ Asset = $path; Guid = $guid }
}

# 只读取本轮来源的双摘要，两种负例依赖不同的字节谓词，不能只凭相同的公共错误判断。
function Get-NegativeAssetHashes([string]$Asset) {
    [ordered]@{
        prefabSha256 = Get-Sha256 (Join-Path $script:Project $Asset)
        metaSha256 = Get-Sha256 (Join-Path $script:Project "$Asset.meta")
    }
}

# 每次由另一个公共入口签发，随后只读核对真正落盘的 .ready；摘要和票据路径仅留内存。
function New-NegativeOffer {
    param([string]$Label, [string]$ConfirmVia, [string]$Asset, [string]$Guid, [hashtable]$Environment)
    $inputValues = [ordered]@{
        phase = 'preview'; assetPath = $Asset; guid = $Guid
        rootId = '2866520659692507341'; transformId = '6267642279656454199'; colliderId = '3607925450391752611'
    }
    $source = Get-NegativeAssetHashes $Asset
    $before = [DateTimeOffset]::UtcNow
    if ($ConfirmVia -eq 'mcp') {
        $previewVia = 'cli'
        $response = Invoke-CliJson -Name "$Label-cli-preview" `
            -Arguments @('run', 'unity.component.remove', '--project', $script:Project, '--input-json',
                (ConvertTo-Json -InputObject $inputValues -Compress)) `
            -Environment $Environment -TimeLimitSeconds $script:ListTimeout
        $json = $response.Json
    }
    else {
        $previewVia = 'mcp'
        $response = Invoke-McpRequest -Name "$Label-mcp-preview" -Method 'tools/call' `
            -Arguments @{ name = 'unity.component.remove'; arguments = $inputValues } `
            -Environment $Environment -TimeLimitSeconds $script:ListTimeout
        $json = Get-McpOperationJson $response "$Label MCP 预览"
        Assert-McpSuccess $response "$Label MCP 预览"
    }
    $after = [DateTimeOffset]::UtcNow
    $offer = Assert-PreviewEnvelope $json "$Label 预览"
    Assert-True ($response.Exit -eq 0) "$Label 预览宿主退出码为 $($response.Exit)，预期 0"
    Assert-True (@($script:IssuedReceipts | Where-Object { $_ -ceq $offer.Receipt }).Count -eq 1) "$Label 预览没有独立签发"

    $ledger = Join-Path $script:Owned 'removal-receipts-v1'
    $ready = Join-Path $ledger "$($offer.Receipt).ready"
    $readyBytes = [IO.File]::ReadAllBytes($ready)
    $entry = ConvertFrom-Json -InputObject ([Text.Encoding]::UTF8.GetString($readyBytes)) -DateKind Offset
    Assert-True ($entry.Id -ceq $offer.Receipt -and $entry.Asset -ceq $Asset -and $entry.Guid -ceq $Guid -and
        $entry.RootId -ceq $inputValues.rootId -and $entry.TransformId -ceq $inputValues.transformId -and
        $entry.ColliderId -ceq $inputValues.colliderId -and $entry.Candidate -ceq $offer.Candidate -and
        $entry.PrefabSha -ceq $source.prefabSha256 -and $entry.MetaSha -ceq $source.metaSha256) "$Label 账本与签发预览不一致"
    Assert-True ($entry.Issued -is [DateTimeOffset] -and $entry.Expires -is [DateTimeOffset] -and
        $offer.ExpiresAt -is [DateTimeOffset] -and $entry.Expires -eq $offer.ExpiresAt -and
        $entry.Issued -ge $before -and $entry.Issued -le $after -and $after -lt $entry.Expires) "$Label 签发时间或公开截止时间不一致"

    $info = [pscustomobject]@{
        Label = $Label; Receipt = $offer.Receipt; Ready = $ready
        ReadySha = [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($readyBytes))
        IssuedAt = $entry.Issued; ExpiresAt = $entry.Expires; Asset = $Asset; Source = $source
        PreviewVia = $previewVia; ConfirmVia = $ConfirmVia
    }
    [void]$script:NegativeOffers.Add($info)
    return $info
}

# 拒绝必须发生在消费和 Stage 之前：检查账本无新增项或内容变化，owned 也没有运行根或其他产物。
function Assert-NegativeStorage([string]$Label) {
    [void](Assert-Ledger $script:NegativeOffers.Count 0 $Label)
    [void](Assert-RunCount 0 $Label)
    $entries = @(Get-ChildItem -LiteralPath (Join-Path $script:Owned 'removal-receipts-v1') -Force)
    Assert-True ($entries.Count -eq $script:NegativeOffers.Count) "$Label 账本有额外条目"
    foreach ($offer in $script:NegativeOffers) {
        Assert-True ((Get-Sha256 $offer.Ready) -ceq $offer.ReadySha) "$Label .ready 内容变化"
    }
    $unexpected = @(Get-ChildItem -LiteralPath $script:Owned -Force | Where-Object {
        !$_.PSIsContainer -or $_.Name -cnotin 'removal-receipts-v1', 'review-audit'
    })
    Assert-True ($unexpected.Count -eq 0) "$Label 审查根出现非账本或审计产物"
}

# 只接受本次调用新增且与公开 proof 对应的拒绝审计，目录内不能有差异、运行引用或其他执行文件。
function Assert-NegativeAudit($Json, [string[]]$Previous, [string]$Label) {
    $auditId = [string]$Json.proof.evidence.reviewAuditId
    Assert-True ($auditId -cmatch '^[0-9a-f]{32}$') "$Label 公开结果缺少合法审计编号"
    $added = @(Get-ChildItem -LiteralPath (Join-Path $script:Owned 'review-audit') -Recurse -File -Force -Filter 'finished.json' |
        Where-Object { $_.FullName -cnotin $Previous })
    Assert-True ($added.Count -eq 1 -and $added[0].Directory.Name -ceq $auditId) "$Label 未新增唯一匹配的审计终态"
    $files = @(Get-ChildItem -LiteralPath $added[0].DirectoryName -Force)
    Assert-True ($files.Count -eq 2 -and @($files | Where-Object {
        $_.PSIsContainer -or $_.Name -cnotin 'started.json', 'finished.json'
    }).Count -eq 0) "$Label 拒绝审计包含额外产物"
    $started = Get-Content -LiteralPath (Join-Path $added[0].DirectoryName 'started.json') -Raw | ConvertFrom-Json
    $finished = Get-Content -LiteralPath $added[0].FullName -Raw | ConvertFrom-Json
    Assert-True ($started.auditId -ceq $auditId -and $started.status -ceq 'started' -and
        $finished.auditId -ceq $auditId -and $finished.phase -ceq 'confirm' -and $finished.outcome -ceq 'rejected' -and
        @($finished.PSObject.Properties).Count -eq 3) "$Label 审计不是无运行引用的 confirm/rejected"
    return $auditId
}

# 公开信封刻意不区分底层原因；分别用时间窗口与双摘要排除另一个条件，并核对来源无额外写入。
function Confirm-NegativeOffer {
    param($Offer, [ValidateSet('expired', 'sourceChanged')][string]$Trigger, [hashtable]$Environment, $ExpectedSnapshot)
    $label = $Offer.Label
    Assert-NegativeStorage "$label-before"
    Assert-SnapshotUnchanged $ExpectedSnapshot (Get-SourceSnapshot) "$label 确认前"
    $source = Get-NegativeAssetHashes $Offer.Asset
    Assert-True ($source.metaSha256 -ceq $Offer.Source.metaSha256) "$label .meta 与签发时不一致"
    $priorAudits = @(Get-ChildItem -LiteralPath (Join-Path $script:Owned 'review-audit') -Recurse -File -Force -Filter 'finished.json' |
        ForEach-Object { $_.FullName })
    $inputValues = [ordered]@{ phase = 'confirm'; receiptId = $Offer.Receipt }
    $before = [DateTimeOffset]::UtcNow
    if ($Trigger -eq 'expired') {
        Assert-True ($before -ge $Offer.ExpiresAt -and $source.prefabSha256 -ceq $Offer.Source.prefabSha256) `
            "$label 到期对照不成立：尚未到期或来源字节已变化"
    }
    else {
        Assert-True ($before -ge $Offer.IssuedAt -and $before -lt $Offer.ExpiresAt -and
            $source.prefabSha256 -cne $Offer.Source.prefabSha256) "$label 来源变化对照不成立：票据不在有效期或 Prefab 未变化"
    }
    if ($Offer.ConfirmVia -eq 'cli') {
        $response = Invoke-CliSecretInput -Name "$label-confirm" -InputJson (ConvertTo-Json -InputObject $inputValues -Compress) `
            -Environment $Environment -TimeLimitSeconds $script:ListTimeout
        $json = $response.Json
        $expectedExit = 5
    }
    else {
        $response = Invoke-McpRequest -Name "$label-confirm" -Method 'tools/call' `
            -Arguments @{ name = 'unity.component.remove'; arguments = $inputValues } `
            -Environment $Environment -TimeLimitSeconds $script:ListTimeout
        $json = Get-McpOperationJson $response "$label 确认"
        Assert-True ($response.Result.isError -is [bool] -and $response.Result.isError) "$label MCP 未返回 isError=true"
        $expectedExit = 0
    }
    $after = [DateTimeOffset]::UtcNow
    Assert-NegativeStorage "$label-after"
    Assert-SnapshotUnchanged $ExpectedSnapshot (Get-SourceSnapshot) "$label 确认后"
    Assert-True ($after -ge $before -and ($Trigger -eq 'expired' -or $after -lt $Offer.ExpiresAt)) "$label 确认时未能保持预期时间窗口"
    Assert-True ($response.Exit -eq $expectedExit) "$label 确认宿主退出码为 $($response.Exit)，预期 $expectedExit"
    Assert-True ($json.status -ceq 'failed' -and $json.data -is [pscustomobject] -and
        @($json.data.PSObject.Properties).Count -eq 0 -and @($json.errors).Count -eq 1) "$label 失败信封或 data 形状不符"
    $errorItem = $json.errors[0]
    Assert-True ($errorItem.code -ceq 'PRECONDITION_FAILED' -and $errorItem.stage -ceq 'confirm' -and
        $errorItem.message -ceq '来源、凭据或隔离证据未通过核验。' -and $errorItem.retryable -is [bool] -and
        !$errorItem.retryable) "$label 不是预期的 PRECONDITION_FAILED/confirm 拒绝"
    foreach ($receipt in $script:IssuedReceipts) {
        Assert-True (!$response.RawJson.Contains($receipt, [StringComparison]::OrdinalIgnoreCase)) "$label 拒绝响应泄漏票据"
    }
    $auditId = Assert-NegativeAudit $json $priorAudits $label
    # Runner 在 Stage 后才会启动 Editor；零消费、零运行且审计无产物是该执行顺序下的未启动证据。
    $script:Evidence.negative[$label] = [ordered]@{
        trigger = $Trigger; previewTransport = $Offer.PreviewVia; previewExitCode = 0
        confirmTransport = $Offer.ConfirmVia; confirmExitCode = $response.Exit
        mcpIsError = if ($Offer.ConfirmVia -eq 'mcp') { $true } else { $null }
        status = 'failed'; code = 'PRECONDITION_FAILED'; stage = 'confirm'; retryable = $false
        assetPath = $Offer.Asset; issuedAt = $Offer.IssuedAt.ToString('o'); expiresAt = $Offer.ExpiresAt.ToString('o')
        confirmStartedAt = $before.ToString('o'); confirmReturnedAt = $after.ToString('o')
        sourceAtIssue = $Offer.Source; sourceAtConfirm = $source; sourceUnchangedByConfirm = $true
        readyUnchanged = $true; consumed = $false; isolatedRuns = 0; deletionNotStarted = $true
        auditId = $auditId; auditOutcome = 'rejected'; responseReceiptLeak = $false
    }
    Write-Step $label ([ordered]@{ trigger = $Trigger; code = 'PRECONDITION_FAILED'; exitCode = $response.Exit; consumed = $false; runs = 0 })
}

# 两张到期票据共享同一等待，只看真实 expiresAt；用单调计时限制等待，避免系统钟回跳时无界等待。
function Wait-NaturalExpiry([DateTimeOffset]$Deadline) {
    $until = $Deadline.AddSeconds(1)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    Write-Step 'expiry-wait' ([ordered]@{ untilUtc = $until.ToUniversalTime().ToString('o'); maxSeconds = $ExpiryWaitTimeoutSeconds })
    while (($remaining = ($until - [DateTimeOffset]::UtcNow).TotalSeconds) -gt 0) {
        $budget = $ExpiryWaitTimeoutSeconds - $timer.Elapsed.TotalSeconds
        Assert-True ($remaining -le $budget) '自然到期等待超出预算；不能提前确认，可增大 -ExpiryWaitTimeoutSeconds。'
        Start-Sleep -Seconds ([Math]::Min(5, $remaining))
    }
    $script:Evidence.expiryWait = [ordered]@{ deadline = $Deadline.ToString('o'); sleptSeconds = [Math]::Round($timer.Elapsed.TotalSeconds, 3) }
}

# 先给到期组发两张独立票据，同时计时；等待窗口内跑另一个资产的变化组，然后只等待剩余时长。
function Invoke-NegativeAcceptance($Baseline, $ChangedFixture, [hashtable]$Environment) {
    $script:NegativeOffers = [System.Collections.Generic.List[object]]::new()
    $script:Evidence.negative = [ordered]@{}
    $expected = $Baseline
    $expiring = @()
    if ($Mode -in 'Negative', 'Expired') {
        $expiring = @(foreach ($via in 'cli', 'mcp') {
            New-NegativeOffer -Label "expired-$via" -ConfirmVia $via -Asset 'Assets/target.prefab' `
                -Guid $fixtureGuid -Environment $Environment
        })
        Assert-SnapshotUnchanged $Baseline (Get-SourceSnapshot) '到期组签发后'
        Assert-NegativeStorage 'expired-issued'
    }
    if ($null -ne $ChangedFixture) {
        $changing = @(foreach ($via in 'cli', 'mcp') {
            New-NegativeOffer -Label "source-changed-$via" -ConfirmVia $via -Asset $ChangedFixture.Asset `
                -Guid $ChangedFixture.Guid -Environment $Environment
        })
        Assert-SnapshotUnchanged $Baseline (Get-SourceSnapshot) '来源变化组签发后'
        Assert-NegativeStorage 'source-changed-issued'

        # 只替换一个合法 YAML 简名，身份、结构、换行、其他字节及 .meta 都保持不变。
        $path = Join-Path $script:Project $ChangedFixture.Asset
        $encoding = [Text.Encoding]::Latin1
        $original = $encoding.GetString([IO.File]::ReadAllBytes($path))
        $oldName = '  m_Name: ClosedSnapshotTarget'
        $pattern = '(?m)^' + [regex]::Escape($oldName) + '(?=\r?$)'
        Assert-True ([regex]::Matches($original, $pattern).Count -eq 1) '合成来源改名锚点不唯一'
        $changedBytes = $encoding.GetBytes([regex]::Replace($original, $pattern, '  m_Name: ChangedSnapshotTarget'))
        [IO.File]::WriteAllBytes($path, $changedBytes)
        $expected = Get-SourceSnapshot
        $changedSha = [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($changedBytes))
        Assert-SnapshotUnchanged $Baseline $expected '故意变更后' -ChangedPath $ChangedFixture.Asset -ChangedSha $changedSha
        foreach ($offer in $changing) { Confirm-NegativeOffer $offer 'sourceChanged' $Environment $expected }
    }
    if ($expiring.Count -gt 0) {
        $latest = $expiring | Sort-Object ExpiresAt | Select-Object -Last 1
        Wait-NaturalExpiry $latest.ExpiresAt
        foreach ($offer in $expiring) { Confirm-NegativeOffer $offer 'expired' $Environment $expected }
    }
    Assert-SnapshotUnchanged $expected (Get-SourceSnapshot) '负例结束'
    $script:Evidence.source.intentionalChange = if ($null -ne $ChangedFixture) { $ChangedFixture.Asset } else { $null }
    $script:Evidence.source.final = $expected
    Assert-SecretInputsRemoved '负例结束'
    Assert-AuditReceiptFree '负例结束'
    Save-StderrIndex
    return [pscustomobject]@{ Status = 'passed'; ExitCode = 0; Reason = '所选 CLI/MCP 负例均以预期条件被拒绝，票据未消费，来源无额外变化。' }
}

# stderr 泄漏扫描共用于两种验收；只把由脚本生成的步骤名、长度与布尔值交给证据写入。
function Save-StderrIndex {
    $details = @(foreach ($entry in $script:ChildStderr) {
        $leak = $false
        foreach ($receipt in $script:IssuedReceipts) {
            if ($entry.Text.Contains($receipt, [StringComparison]::OrdinalIgnoreCase)) { $leak = $true }
        }
        [ordered]@{ name = $entry.Name; length = $entry.Text.Length; receiptLeak = $leak }
    })
    $script:Evidence.stderr = $details
    $leakNames = @($details | Where-Object { $_.receiptLeak } | ForEach-Object { $_.name })
    Assert-True ($leakNames.Count -eq 0) ('票据出现在子进程 stderr：' + ($leakNames -join ','))
}

# 主验收：默认关闭 -> 部分配置关闭 -> 四项齐全发现 -> 双向真实流程 -> 拒绝/重放/来源/stderr。
function Invoke-Acceptance {
    $changedFixture = if ($Mode -in 'Negative', 'SourceChanged') { New-ChangedFixture } else { $null }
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
    if ($Mode -ne 'Default') {
        $script:Evidence.source.directories = @($baseline.Directories)
        return Invoke-NegativeAcceptance $baseline $changedFixture $fullEnvironment
    }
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

    Save-StderrIndex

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
$script:Evidence.exitCode = $outcome.ExitCode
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
        schemaVersion = 1; mode = $Mode; status = 'failed'; exitCode = 4; reason = $outcome.Reason; area = $script:AreaDir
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

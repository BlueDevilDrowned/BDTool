#requires -Version 7.5
<#
.SYNOPSIS
    对已构建的 CLI/MCP DLL 做默认目录、调用和 Activity 的进程级验收。
.DESCRIPTION
    不构建、不启动 Unity。缺省时各宿主读取各自发布目录；-CatalogPath 为共同的只读
    覆盖，不证明默认打包一致性。只在 M7TestArea 新建并保留隔离夹具。
    成功输出 JSON 证据索引，失败退出 1。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$CliDll,
    [Parameter(Mandatory)][string]$McpDll,
    [string]$AreaRoot = 'E:/AI/BDTools/M7TestArea',
    [string]$CatalogPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$timeout = 30000
$catalogUri = 'bdtool://catalog/operations'

# 保留 JSON 原生类型与大小写；忽略对象属性排列，不重排数组或忽略 Schema 关键字。
function Read-Json([string]$Text, [string]$Label) {
    try {
        $options = [System.Text.Json.JsonDocumentOptions]@{ MaxDepth = 128 }
        $doc = [System.Text.Json.JsonDocument]::Parse($Text, $options)
        try { return $doc.RootElement.Clone() } finally { $doc.Dispose() }
    } catch { throw "${Label}: 非法 JSON：$($_.Exception.Message)" }
}

function Assert-Check([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Get-Field($Node, [string]$Name, [string]$Label, [string]$Kind) {
    $field = [System.Text.Json.JsonElement]::new()
    Assert-Check ($Node.ValueKind -eq 'Object' -and $Node.TryGetProperty($Name, [ref]$field)) "${Label}: 缺少 $Name。"
    if ($Kind) {
        $ok = if ($Kind -ceq 'Boolean') { $field.ValueKind -in @('True', 'False') } else { $field.ValueKind -eq $Kind }
        Assert-Check $ok "${Label}.${Name}: 预期 $Kind，实际 $($field.ValueKind)。"
    }
    return $field
}

function Assert-JsonEqual($Left, $Right, [string]$Label) {
    Assert-Check ([System.Text.Json.JsonElement]::DeepEquals($Left, $Right)) "${Label}: JSON 结构或值不一致。"
}

# 检查每一级祖先，避免夹具经 junction/symlink 写出测试区。
function Get-IsolatedArea([string]$Path) {
    $boundary = [IO.Path]::GetFullPath('E:/AI/BDTools/M7TestArea')
    $resolved = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Path))
    $comparison = [StringComparison]::OrdinalIgnoreCase
    Assert-Check ($resolved.Equals($boundary, $comparison) -or
        $resolved.StartsWith($boundary + [IO.Path]::DirectorySeparatorChar, $comparison)) "AreaRoot 必须在 $boundary 内。"
    for ($dir = [IO.DirectoryInfo]::new($resolved); $dir; $dir = $dir.Parent) {
        $entry = Get-Item -LiteralPath $dir.FullName -Force -ErrorAction SilentlyContinue
        if ($entry) {
            Assert-Check ($entry -is [IO.DirectoryInfo] -and -not ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) "夹具路径不是普通目录：$($dir.FullName)"
        }
    }
    return $resolved
}

function Get-InputFile([string]$Path) {
    $item = Get-Item -LiteralPath $Path
    Assert-Check ($item -is [IO.FileInfo]) "需要文件：$Path"
    return [ordered]@{ path = $item.FullName; sha256 = (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash }
}

# 子进程不继承宿主/Unity 配置、启动钩子或发现 PATH；临时和用户目录均指向本轮夹具。
function Start-HostProcess([string]$Dll, [string[]]$Arguments, [bool]$Stdio) {
    $info = [Diagnostics.ProcessStartInfo]::new($dotnet)
    $info.WorkingDirectory = $project
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $Stdio
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = $utf8
    $info.StandardErrorEncoding = $utf8
    if ($Stdio) { $info.StandardInputEncoding = $utf8 }
    foreach ($argument in @($Dll) + $Arguments) { $info.ArgumentList.Add($argument) }
    $info.Environment.Clear()
    foreach ($name in @('SystemRoot', 'WINDIR', 'OS', 'PROCESSOR_ARCHITECTURE')) {
        $value = [Environment]::GetEnvironmentVariable($name)
        if ($value) { $info.Environment[$name] = $value }
    }
    $info.Environment['PATH'] = [IO.Path]::GetDirectoryName($dotnet)
    foreach ($name in @('TEMP', 'TMP', 'TMPDIR')) { $info.Environment[$name] = $tempDir }
    foreach ($name in @('HOME', 'USERPROFILE', 'APPDATA', 'LOCALAPPDATA', 'DOTNET_CLI_HOME')) {
        $info.Environment[$name] = $privateHome
    }
    $info.Environment['DOTNET_NOLOGO'] = '1'
    $info.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $info.Environment['DOTNET_EnableDiagnostics'] = '0'
    $process = [Diagnostics.Process]::Start($info)
    Assert-Check ($null -ne $process) "无法启动 $Dll。"
    return $process
}

# 只停止本轮直接启动的 dotnet 子进程，不杀进程树。
function Close-HostProcess([Diagnostics.Process]$Process) {
    try {
        if (-not $Process.HasExited) {
            try { $Process.Kill() } catch [InvalidOperationException] { if (-not $Process.HasExited) { throw } }
            Assert-Check ($Process.WaitForExit(5000)) '未能确认本轮子进程退出。'
        }
    } finally { $Process.Dispose() }
}

function Invoke-CliJson([string[]]$Arguments, [int]$ExpectedExit = 0) {
    $label = 'CLI ' + ($Arguments[0..([Math]::Min($Arguments.Length - 1, 2))] -join ' ')
    $process = Start-HostProcess $cli.path ($Arguments + $commonArgs + '--json') $false
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        Assert-Check ($process.WaitForExit($timeout)) "${label}: 进程超时。"
        Assert-Check ([Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($stdout, $stderr), 5000)) "${label}: 管道未关闭。"
        if ($process.ExitCode -ne $ExpectedExit) {
            $sample = $stdout.Result.Substring(0, [Math]::Min(1200, $stdout.Result.Length))
            throw "${label}: 退出码 $($process.ExitCode)，预期 $ExpectedExit。stderr=$($stderr.Result) stdout=$sample"
        }
        return Read-Json $stdout.Result $label
    } finally { Close-HostProcess $process }
}

# MCP 每个请求有递增 ID 和响应期限；只跳过通知，不接受未请求的服务端调用。
function Send-McpFrame([string]$Method, $Params, [switch]$Notification) {
    $message = [ordered]@{ jsonrpc = '2.0'; method = $Method; params = $Params }
    if (-not $Notification) { $session.nextId++; $message.id = $session.nextId }
    $line = ConvertTo-Json -InputObject $message -Compress -Depth 20
    Assert-Check ($mcpProcess.StandardInput.WriteLineAsync($line).Wait($timeout)) "MCP ${Method}: 写入超时。"
    Assert-Check ($mcpProcess.StandardInput.FlushAsync().Wait($timeout)) "MCP ${Method}: flush 超时。"
}

function Invoke-McpRequest([string]$Method, $Params) {
    Send-McpFrame $Method $Params
    $label = "MCP $Method"
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        $remaining = $timeout - $clock.ElapsedMilliseconds
        Assert-Check ($remaining -gt 0) "${label}: 响应超时。"
        $read = $mcpProcess.StandardOutput.ReadLineAsync()
        Assert-Check ($read.Wait([int]$remaining)) "${label}: 响应超时。"
        Assert-Check ($null -ne $read.Result) "${label}: 响应前 stdout 已关闭。"
        $frame = Read-Json $read.Result $label
        Assert-Check ((Get-Field $frame jsonrpc $label String).GetString() -ceq '2.0') "${label}: 非 JSON-RPC 2.0 帧。"
        $id = [System.Text.Json.JsonElement]::new()
        if (-not $frame.TryGetProperty('id', [ref]$id)) {
            $notification = (Get-Field $frame method $label String).GetString()
            Assert-Check ($notification.StartsWith('notifications/', [StringComparison]::Ordinal)) "${label}: 非预期帧 $notification。"
            continue
        }
        Assert-Check ($id.ValueKind -eq 'Number' -and $id.GetInt32() -eq $session.nextId) "${label}: 响应 ID 不匹配。"
        $rpcError = [System.Text.Json.JsonElement]::new()
        if ($frame.TryGetProperty('error', [ref]$rpcError)) { throw "${label}: JSON-RPC error $($rpcError.GetRawText())" }
        return Get-Field $frame result $label Object
    }
}

# 完整消费真实 nextCursor；空/重复游标或超过保护上限均失败，不伪造第二页。
function Get-McpPages([string]$Method, [string]$Field) {
    $items = [Collections.Generic.List[System.Text.Json.JsonElement]]::new()
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $parameters = @{}
    for ($page = 1; $page -le 256; $page++) {
        $result = Invoke-McpRequest $Method $parameters
        foreach ($item in (Get-Field $result $Field $Method Array).EnumerateArray()) { $items.Add($item) }
        $next = [System.Text.Json.JsonElement]::new()
        if (-not $result.TryGetProperty('nextCursor', [ref]$next) -or $next.ValueKind -eq 'Null') {
            return @{ items = $items; pages = $page }
        }
        Assert-Check ($next.ValueKind -eq 'String' -and -not [string]::IsNullOrWhiteSpace($next.GetString()) -and
            $seen.Add($next.GetString())) "MCP ${Method}: 空或重复的 nextCursor。"
        $parameters = @{ cursor = $next.GetString() }
    }
    throw "MCP ${Method}: 超过 256 页，未完成验收。"
}

# structuredContent 是业务结果；text 是现有实现的镜像，不能拿来填补缺失字段。
function Invoke-McpOperation([string]$Id, $Arguments, [bool]$ExpectedError = $false) {
    $label = "MCP tools/call $Id"
    $wire = Invoke-McpRequest 'tools/call' @{ name = $Id; arguments = $Arguments }
    $isError = [System.Text.Json.JsonElement]::new()
    $failed = $false # 成功可省略默认的 false；业务失败必须显式 true。
    if ($wire.TryGetProperty('isError', [ref]$isError)) {
        Assert-Check ($isError.ValueKind -in @('True', 'False')) "${label}: isError 不是布尔值。"
        $failed = $isError.GetBoolean()
    }
    Assert-Check ($failed -eq $ExpectedError) "${label}: isError=$failed，预期 $ExpectedError。"
    $structured = Get-Field $wire structuredContent $label Object
    $blocks = Get-Field $wire content $label Array
    Assert-Check ($blocks.GetArrayLength() -eq 1 -and
        (Get-Field $blocks[0] type $label String).GetString() -ceq 'text') "${label}: 应有一个 JSON text 镜像。"
    $mirror = Read-Json (Get-Field $blocks[0] text $label String).GetString() "$label text"
    Assert-JsonEqual $structured $mirror "$label structuredContent ↔ text"
    return $structured
}

function Get-CompletedData($Result, [string]$Label) {
    Assert-Check ((Get-Field $Result status $Label String).GetString() -ceq 'completed' -and
        (Get-Field $Result errors $Label Array).GetArrayLength() -eq 0) "${Label}: 未正常完成。"
    return Get-Field $Result data $Label Object
}

# 集合按序号键比较，不依赖枚举顺序，也不允许重复条目相互覆盖。
function New-Index($Items, [string]$Key, [string]$Label) {
    $map = [Collections.Generic.Dictionary[string, System.Text.Json.JsonElement]]::new([StringComparer]::Ordinal)
    foreach ($item in $Items) {
        $name = (Get-Field $item $Key $Label String).GetString()
        Assert-Check (-not [string]::IsNullOrWhiteSpace($name) -and $map.TryAdd($name, $item)) "${Label}: 重复或空的 ${Key} '$name'。"
    }
    return ,$map
}

function Assert-SameKeys($Left, $Right, [string]$Label) {
    $missing = @($Left.Keys | Sort-Object -CaseSensitive | Where-Object { -not $Right.ContainsKey($_) })
    $extra = @($Right.Keys | Sort-Object -CaseSensitive | Where-Object { -not $Left.ContainsKey($_) })
    Assert-Check ($missing.Count -eq 0 -and $extra.Count -eq 0) "${Label}: 右侧缺失 [$($missing -join ', ')]；右侧额外 [$($extra -join ', ')]。"
}

# CLI/MCP list、describe 与 Resource 是目录视图；tools/list 仅投影已实现且 available 的条目。
function Test-Catalog($Tools, $Resource) {
    $label = 'operations.list'
    $cliList = Get-CompletedData (Invoke-CliJson @('operations', 'list')) "CLI $label"
    $mcpList = Get-CompletedData (Invoke-McpOperation $label @{}) "MCP $label"
    $cliAll = New-Index ((Get-Field $cliList operations $label Array).EnumerateArray()) id "CLI $label"
    $mcpAll = New-Index ((Get-Field $mcpList operations $label Array).EnumerateArray()) id "MCP $label"
    $resourceAll = New-Index ((Get-Field $Resource operations $catalogUri Array).EnumerateArray()) id $catalogUri
    $toolMap = New-Index $Tools.items name 'MCP tools/list'
    Assert-Check ($cliAll.Count -gt 0) 'CLI 公共目录为空。'
    Assert-SameKeys $cliAll $mcpAll 'CLI operations.list ↔ MCP operations.list'
    Assert-SameKeys $cliAll $resourceAll 'CLI operations.list ↔ MCP catalog Resource'
    $eligible = [Collections.Generic.Dictionary[string, System.Text.Json.JsonElement]]::new([StringComparer]::Ordinal)
    $allIds = @($cliAll.Keys | Sort-Object -CaseSensitive)
    foreach ($id in $allIds) {
        $summary = $cliAll[$id]
        Assert-JsonEqual $summary $mcpAll[$id] "$id CLI ↔ MCP list 摘要"
        if ((Get-Field $summary implemented $id Boolean).GetBoolean() -and
            (Get-Field $summary availability $id String).GetString() -ceq 'available') { $eligible.Add($id, $summary) }
    }
    Assert-SameKeys $eligible $toolMap 'CLI 默认可调用操作 ↔ MCP tools/list'
    $projection = [ordered]@{ inputSchemaJson = 'inputSchema'; resultSchemaJson = 'outputSchema' }
    foreach ($id in $allIds) {
        $cliData = Get-CompletedData (Invoke-CliJson @('operations', 'describe', $id)) "CLI describe $id"
        $mcpData = Get-CompletedData (Invoke-McpOperation 'operations.describe' @{ operationId = $id }) "MCP describe $id"
        $detail = Get-Field $cliData operation $id Object
        $mcpDetail = Get-Field $mcpData operation $id Object
        $resourceDetail = $resourceAll[$id]
        foreach ($field in $cliAll[$id].EnumerateObject()) {
            Assert-JsonEqual $field.Value (Get-Field $detail $field.Name $id) "$id list ↔ CLI describe $($field.Name)"
            Assert-JsonEqual $field.Value (Get-Field $mcpDetail $field.Name $id) "$id list ↔ MCP describe $($field.Name)"
            Assert-JsonEqual $field.Value (Get-Field $resourceDetail $field.Name $id) "$id list ↔ catalog Resource $($field.Name)"
        }
        foreach ($key in $projection.Keys) {
            $source = "${id}.${key}"
            $cliSchema = Read-Json (Get-Field $detail $key "CLI $id" String).GetString() "CLI $source"
            $mcpSchema = Read-Json (Get-Field $mcpDetail $key "MCP describe $id" String).GetString() "MCP describe $source"
            $resourceSchema = Read-Json (Get-Field $resourceDetail $key $catalogUri String).GetString() "Resource $source"
            Assert-Check ($cliSchema.ValueKind -eq 'Object') "CLI ${source}: Schema 不是 JSON 对象。"
            Assert-JsonEqual $cliSchema $mcpSchema "$source CLI ↔ MCP describe"
            Assert-JsonEqual $cliSchema $resourceSchema "$source CLI ↔ catalog Resource"
            if ($eligible.ContainsKey($id)) {
                $toolField = $projection[$key]
                Assert-JsonEqual $cliSchema (Get-Field $toolMap[$id] $toolField $id Object) "$source CLI ↔ MCP $toolField"
            }
        }
    }
    return @{ allIds = $allIds; callableIds = @($eligible.Keys | Sort-Object -CaseSensitive) }
}

function Get-ActivityIndex([int]$ExpectedCount) {
    $label = 'CLI activity list'
    $result = Invoke-CliJson @('activity', 'list')
    $items = Get-Field $result items $label Array
    Assert-Check ((Get-Field $result count $label Number).GetInt32() -eq $ExpectedCount -and
        $items.GetArrayLength() -eq $ExpectedCount -and
        (Get-Field $result unreadableFiles $label Array).GetArrayLength() -eq 0 -and
        (Get-Field $result warnings $label Array).GetArrayLength() -eq 0) "${label}: 预期 $ExpectedCount 条可读记录且无告警。"
    return ,(New-Index ($items.EnumerateArray()) activityId $label)
}

# Activity 没有 MCP 查询入口；通过 CLI 查询两端写入的记录，并与落盘记录和调用结果交叉核对。
function Test-ActivityRecord($Summary, [string]$Id, $Case) {
    $label = "Activity $($Case.source)/$($Case.status) [$Id]"
    $record = Invoke-CliJson @('activity', 'show', $Id)
    $expected = [ordered]@{ activityId = $Id; traceId = $Id; operationId = 'workspace.read'; source = $Case.source; status = $Case.status }
    foreach ($key in $expected.Keys) {
        Assert-Check ((Get-Field $record $key $label String).GetString() -ceq $expected[$key]) "${label}: $key 不符。"
    }
    foreach ($key in @('activityId', 'operationId', 'source', 'status', 'startedAt', 'finishedAt', 'providerId', 'jobId')) {
        Assert-JsonEqual (Get-Field $Summary $key $label) (Get-Field $record $key $label) "$label list ↔ show $key"
    }
    $actor = Get-Field $record actor $label Object
    Assert-Check ((Get-Field $actor type $label String).GetString() -ceq 'ai' -and
        (Get-Field $actor agentId $label String).GetString() -ceq '' -and
        (Get-Field $actor sessionId $label String).GetString() -ceq '' -and
        (Get-Field $record providerId $label String).GetString() -ceq 'local' -and
        (Get-Field $record exitCode $label Number).GetInt32() -eq $Case.exitCode -and
        (Get-Field $Summary errorCode $label String).GetString() -ceq $Case.errorCode -and
        -not (Get-Field $Summary hasArtifacts $label Boolean).GetBoolean()) "${label}: Actor/Provider/exitCode/errorCode/hasArtifacts 不正确。"
    Assert-JsonEqual (Get-Field $Summary actorType $label) (Get-Field $actor type $label) "$label actor.type"
    Assert-JsonEqual (Get-Field $Summary agentId $label) (Get-Field $actor agentId $label) "$label actor.agentId"
    $started = (Get-Field $record startedAt $label String).GetDateTimeOffset()
    $finished = (Get-Field $record finishedAt $label String).GetDateTimeOffset()
    Assert-Check ($started -ne [DateTimeOffset]::MinValue -and $finished -ge $started -and
        (Get-Field $Summary durationMilliseconds $label Number).GetInt64() -ge 0) "${label}: 时间戳/耗时不正确。"
    foreach ($key in @('parentActivityId', 'stdoutArtifact', 'stderrArtifact')) { $null = Get-Field $record $key $label Null }
    foreach ($key in @('changedAssets', 'artifacts')) {
        Assert-JsonEqual (Get-Field $Case.envelope $key $label Array) (Get-Field $record $key $label Array) "$label $key"
    }
    if ($Case.errorCode) {
        $errors = Get-Field $Case.envelope errors $label Array
        Assert-JsonEqual $errors[0] (Get-Field $record error $label Object) "$label error"
    } else { $null = Get-Field $record error $label Null }
    foreach ($key in @('input', 'output')) {
        $payload = Get-Field $record $key $label Object
        $null = Get-Field $payload redacted $label Boolean
        $null = Get-Field $payload artifact $label Null
        $preview = Read-Json (Get-Field $payload previewJson $label String).GetString() "$label $key.previewJson"
        if ($key -ceq 'input') { Assert-JsonEqual $Case.input $preview "$label input.previewJson" }
        else {
            foreach ($field in @('status', 'errors')) {
                Assert-JsonEqual (Get-Field $Case.envelope $field $label) (Get-Field $preview $field $label) "$label output.previewJson.$field"
            }
        }
    }
    $utcDay = $started.UtcDateTime.ToString('yyyyMMdd', [Globalization.CultureInfo]::InvariantCulture)
    $path = Join-Path $project ".bdtool/state/activity/$utcDay/$Id.json"
    Assert-JsonEqual $record (Read-Json ([IO.File]::ReadAllText($path, $utf8)) $path) "$label show ↔ 落盘文件"
    return [ordered]@{ activityId = $Id; source = $Case.source; status = $Case.status; exitCode = $Case.exitCode; errorCode = $Case.errorCode; path = $path }
}

# 先验证四个代表调用，避免后续目录 describe 记录挤过 CLI Activity 的 100 条上限。
function Test-CallsAndActivity([string]$Fixture) {
    $null = Get-ActivityIndex 0 # tools/list、resources/list/read(catalog) 不进 Gateway。
    $cases = @{}
    foreach ($sample in @(
        @{ path = 'Assets/parity.txt'; status = 'completed'; exitCode = 0; errorCode = '' },
        @{ path = 'Assets/missing.txt'; status = 'failed'; exitCode = 2; errorCode = 'NOT_FOUND' }
    )) {
        $argsObject = @{ relativePath = $sample.path }
        $inputText = ConvertTo-Json -InputObject $argsObject -Compress
        $inputJson = Read-Json $inputText 'workspace.read 输入'
        $cliResult = Invoke-CliJson @('run', 'workspace.read', '--input-json', $inputText) $sample.exitCode
        $mcpResult = Invoke-McpOperation 'workspace.read' $argsObject ($sample.exitCode -ne 0)
        $label = "workspace.read/$($sample.status)"
        Assert-JsonEqual $cliResult $mcpResult "$label CLI ↔ MCP 业务信封"
        if ($sample.exitCode -eq 0) {
            $data = Get-CompletedData $cliResult $label
            $sha = (Get-FileHash -LiteralPath (Join-Path $project $sample.path) -Algorithm SHA256).Hash
            Assert-Check ((Get-Field $data relativePath $label String).GetString() -ceq $sample.path -and
                (Get-Field $data content $label String).GetString() -ceq $Fixture -and
                (Get-Field $data length $label Number).GetInt32() -eq $utf8.GetByteCount($Fixture) -and
                (Get-Field $data sha256 $label String).GetString() -ieq $sha) "${label}: 读取内容、路径、长度或 SHA256 错误。"
        } else {
            $errors = Get-Field $cliResult errors $label Array
            Assert-Check ((Get-Field $cliResult status $label String).GetString() -ceq $sample.status -and
                $errors.GetArrayLength() -eq 1 -and (Get-Field $errors[0] code $label String).GetString() -ceq $sample.errorCode -and
                (Get-Field $errors[0] stage $label String).GetString() -ceq 'workspace' -and
                -not (Get-Field $errors[0] retryable $label Boolean).GetBoolean()) "${label}: 缺失文件错误语义不正确。"
        }
        foreach ($source in @('cli', 'mcp')) {
            $cases["$source/$($sample.status)"] = @{ source = $source; status = $sample.status; exitCode = $sample.exitCode;
                errorCode = $sample.errorCode; envelope = $cliResult; input = $inputJson }
        }
    }
    $activities = Get-ActivityIndex 4
    foreach ($id in @($activities.Keys | Sort-Object -CaseSensitive)) {
        Assert-Check ($id -cmatch '^[0-9a-f]{32}$') "非法 Activity ID：$id"
        $summary = $activities[$id]
        $source = (Get-Field $summary source $id String).GetString()
        $status = (Get-Field $summary status $id String).GetString()
        $key = "$source/$status"
        Assert-Check ($cases.ContainsKey($key)) "Activity $id 出现意外或重复的来源/状态：$key"
        Test-ActivityRecord $summary $id $cases[$key]
        $cases.Remove($key)
    }
    Assert-Check ($cases.Count -eq 0) "缺少 Activity：$($cases.Keys -join ', ')"
    Assert-SameKeys $activities (Get-ActivityIndex 4) 'Activity list/show 查询前后'
}

$runRoot = $null
$mcpProcess = $null
$mcpStderr = $null
try {
    $safeArea = Get-IsolatedArea $AreaRoot
    $dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
    $cli = Get-InputFile $CliDll
    $mcp = Get-InputFile $McpDll
    Assert-Check ([IO.Path]::GetExtension($cli.path) -ieq '.dll' -and [IO.Path]::GetExtension($mcp.path) -ieq '.dll') 'CliDll 与 McpDll 必须是 DLL。'
    if ($CatalogPath) {
        $mode = 'explicit'
        $cliCatalog = $mcpCatalog = Get-InputFile $CatalogPath
    } else {
        $mode = 'bundled-default'
        $cliCatalog = Get-InputFile (Join-Path ([IO.Path]::GetDirectoryName($cli.path)) 'catalog/operations.json')
        $mcpCatalog = Get-InputFile (Join-Path ([IO.Path]::GetDirectoryName($mcp.path)) 'catalog/operations.json')
    }
    $runRoot = Join-Path $safeArea ('catalog-parity-' + [Guid]::NewGuid().ToString('N'))
    $null = Get-IsolatedArea $runRoot
    Assert-Check (-not (Test-Path -LiteralPath $runRoot)) "运行目录已存在：$runRoot"
    $project = Join-Path $runRoot 'project'
    $tempDir = Join-Path $runRoot 'tmp'
    $privateHome = Join-Path $runRoot 'home'
    foreach ($directory in @((Join-Path $project 'Assets'), $tempDir, $privateHome)) { $null = [IO.Directory]::CreateDirectory($directory) }
    $fixture = "BDTool 目录验收：真实 UTF-8 文本。`n"
    [IO.File]::WriteAllText((Join-Path $project 'Assets/parity.txt'), $fixture, $utf8)
    $commonArgs = @('--project', $project)
    if ($CatalogPath) { $commonArgs += @('--catalog', $cliCatalog.path) }

    $mcpProcess = Start-HostProcess $mcp.path (@('serve') + $commonArgs) $true
    $mcpStderr = $mcpProcess.StandardError.ReadToEndAsync()
    $session = @{ nextId = 0 }
    $protocol = '2025-11-25'
    $init = Invoke-McpRequest initialize @{
        protocolVersion = $protocol; capabilities = @{}; clientInfo = @{ name = 'bdtool-public-catalog-parity'; version = '1.0' }
    }
    $serverInfo = Get-Field $init serverInfo initialize Object
    $serverCaps = Get-Field $init capabilities initialize Object
    $null = Get-Field $serverCaps tools 'initialize capabilities' Object
    $null = Get-Field $serverCaps resources 'initialize capabilities' Object
    $serverVersion = (Get-Field $serverInfo version initialize String).GetString()
    $negotiated = (Get-Field $init protocolVersion initialize String).GetString()
    Assert-Check ($negotiated -ceq $protocol -and (Get-Field $serverInfo name initialize String).GetString() -ceq 'BDTool' -and
        -not [string]::IsNullOrWhiteSpace($serverVersion)) "MCP initialize: 不支持协商版本 $negotiated（请求 $protocol）或非 BDTool 宿主。"
    Send-McpFrame 'notifications/initialized' @{} -Notification

    $tools = Get-McpPages 'tools/list' tools
    $resources = Get-McpPages 'resources/list' resources
    $resourceIndex = New-Index $resources.items uri 'MCP resources/list'
    Assert-Check ($resourceIndex.ContainsKey($catalogUri)) "MCP resources/list 未公开 $catalogUri。"
    $catalogResult = Invoke-McpRequest 'resources/read' @{ uri = $catalogUri }
    $contents = Get-Field $catalogResult contents $catalogUri Array
    Assert-Check ($contents.GetArrayLength() -eq 1 -and
        (Get-Field $contents[0] uri $catalogUri String).GetString() -ceq $catalogUri -and
        (Get-Field $contents[0] mimeType $catalogUri String).GetString() -ceq 'application/json') "MCP ${catalogUri}: Resource 内容外壳不正确。"
    $resource = Read-Json (Get-Field $contents[0] text $catalogUri String).GetString() $catalogUri
    $contractVersion = (Get-Field $resource contractVersion $catalogUri String).GetString()
    Assert-Check (-not [string]::IsNullOrWhiteSpace($contractVersion)) 'MCP catalog Resource 缺少有效 contractVersion。'

    $activity = @(Test-CallsAndActivity $fixture)
    $parity = Test-Catalog $tools $resource
    $mcpProcess.StandardInput.Close()
    Assert-Check ($mcpProcess.WaitForExit(5000) -and $mcpProcess.ExitCode -eq 0) 'MCP 未在 EOF 后正常退出。'
    ConvertTo-Json -Depth 8 -InputObject ([ordered]@{
        passed = $true; runRoot = $runRoot; project = $project; catalogMode = $mode
        cli = $cli; mcp = $mcp; cliCatalog = $cliCatalog; mcpCatalog = $mcpCatalog
        protocolVersion = $negotiated; serverVersion = $serverVersion; contractVersion = $contractVersion
        toolPages = $tools.pages; resourcePages = $resources.pages
        catalogOperationCount = $parity.allIds.Count; callableOperationCount = $parity.callableIds.Count
        schemaPairsChecked = $parity.allIds.Count; callableSchemaPairsChecked = $parity.callableIds.Count
        catalogOperations = $parity.allIds; callableOperations = $parity.callableIds; activity = $activity
    })
} catch {
    [Console]::Error.WriteLine("公共目录 parity FAIL：$($_.Exception.Message)；夹具：$runRoot")
    if ($mcpProcess -and $mcpProcess.HasExited -and $mcpStderr -and $mcpStderr.IsCompletedSuccessfully) {
        $log = $mcpStderr.Result.Trim()
        if ($log) { [Console]::Error.WriteLine('MCP stderr: ' + $log.Substring([Math]::Max(0, $log.Length - 2000))) }
    }
    exit 1
} finally {
    if ($mcpProcess) { Close-HostProcess $mcpProcess }
}

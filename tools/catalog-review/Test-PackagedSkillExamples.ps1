#Requires -Version 7.4
<#
.SYNOPSIS
核对同一真实 CLI 的随包 Skill、公开目录与固定命令示例；不调用写操作（包括 dry-run）。
.PARAMETER CliPath
已构建的 bdtool.dll 或 bdtool.exe；必须与随包 skills/ 相邻，不回退到源码目录。
.PARAMETER ScratchRoot
M7TestArea 下已存在的目录；本轮在其内创建唯一的空项目，保留 CLI Activity 供复查。
.NOTES
示例用单行 bdtool 命令（代码围栏、独立行或行内代码）；只识别脚本明确支持的路由与选项。
#>
param(
    [Parameter(Mandatory)][string]$CliPath,
    [string]$ScratchRoot = 'E:/AI/BDTools/M7TestArea'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$testArea = [IO.Path]::GetFullPath('E:/AI/BDTools/M7TestArea')
$skillNames = 'bdtool-overview', 'bdtool-unity-work'
$operationIdPattern = '[a-z][a-z0-9-]*(?:\.[a-z][a-z0-9-]*)+'

# 先做路径约束再解析文件，禁止借符号链接或目录联接跨出指定位置。
function Test-UnderRoot([string]$Path, [string]$Root) {
    $rootPath = [IO.Path]::TrimEndingDirectorySeparator($Root)
    return $Path.Equals($rootPath, [StringComparison]::OrdinalIgnoreCase) -or
        $Path.StartsWith($rootPath + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)
}

function Get-PlainItem([string]$Path, [bool]$Directory) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item -isnot [IO.FileSystemInfo] -or $item.PSIsContainer -ne $Directory) {
        throw "路径类型不符：$Path"
    }
    for ($entry = $item; $null -ne $entry;) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "拒绝重解析路径：$($entry.FullName)" }
        $entry = if ($entry -is [IO.DirectoryInfo]) { $entry.Parent } else { $entry.Directory }
    }
    return $item
}

# 逐层枚举两棵树，防止仅比较共有 Markdown 而漏掉多包、少包或二进制引用漂移。
function Get-SkillInventory([string]$Root) {
    $null = Get-PlainItem $Root $true
    $files = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($Root)
    while ($pending.Count) {
        foreach ($item in Get-ChildItem -LiteralPath ($pending.Pop()) -Force) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "拒绝重解析路径：$($item.FullName)" }
            if ($item.PSIsContainer) { $pending.Push($item.FullName); continue }
            $key = [IO.Path]::GetRelativePath($Root, $item.FullName).Replace('\', '/')
            $files.Add($key, $item.FullName)
        }
    }
    return ,$files
}

# 只解析受支持的示例文法。参数是数据，永远不会被当作 PowerShell 或其他 Shell 源码执行。
function ConvertFrom-SkillCommand([string]$Line, [string]$Location) {
    $example = @{ location = $Location; target = ''; inputJson = '{}'; dryRun = $false }
    $prefix = '^bdtool[ \t]+'
    $suffix = '(?:[ \t]+--json)?$'
    if ($Line -cmatch ($prefix + '(doctor|context)(?:[ \t]+--project[ \t]+<项目路径>)?' + $suffix)) {
        $example.route = $Matches[1]
        $example.id = if ($example.route -ceq 'doctor') { 'system.doctor' } else { 'project.context' }
    } elseif ($Line -cmatch ($prefix + 'operations[ \t]+list' + $suffix)) {
        $example.route = $example.id = 'operations.list'
    } elseif ($Line -cmatch ($prefix + "operations[ \t]+describe[ \t]+($operationIdPattern)" + $suffix)) {
        $example.route = $example.id = 'operations.describe'
        $example.target = $Matches[1]
        $example.inputJson = ConvertTo-Json -Compress @{ operationId = $example.target }
    } elseif ($Line -cmatch ($prefix + "run[ \t]+($operationIdPattern)" + '(?:[ \t]+--input-json[ \t]+''([^'']+)'')?([ \t]+--dry-run)?' + $suffix)) {
        $example.route = 'run'
        $example.id = $Matches[1]
        if ($Matches.ContainsKey(2)) { $example.inputJson = $Matches[2] }
        $example.dryRun = $Matches.ContainsKey(3)
    } else {
        throw "${Location}：未知或未受支持的固定命令语法。"
    }
    return $example
}

# 所有 Markdown 都参与发现。Shell 围栏不能夹杂其他命令；其他围栏也不允许藏未识别的 bdtool 调用。
function Find-SkillExamples([string]$Path, [string]$RelativePath) {
    $fence = ''
    $shell = $false
    $lines = [IO.File]::ReadAllLines($Path, [Text.UTF8Encoding]::new($false, $true))
    for ($index = 0; $index -lt $lines.Length; $index++) {
        $line = ($lines[$index] -replace '^(?:\s*>[ \t]?)+', '').Trim()
        $location = "${RelativePath}:$($index + 1)"
        if (!$fence -and $line -match '^(?<marker>`{3,}|~{3,})(?<info>[^`~]*)$') {
            $fence = $Matches.marker
            $language = ($Matches.info.Trim() -split '\s+', 2)[0]
            $shell = $language -in 'powershell', 'pwsh', 'ps1', 'sh', 'bash', 'zsh', 'fish', 'bat', 'cmd', 'shell', 'console', 'terminal', 'shell-session'
        } elseif ($fence) {
            if ($line -match ('^' + [regex]::Escape($fence) + [regex]::Escape($fence.Substring(0, 1)) + '*$')) {
                $fence = ''
            } elseif ($line -match '^bdtool\b' -or ($line -and $shell)) {
                ConvertFrom-SkillCommand $line $location
            } elseif ($line -match '(^|[^\w.-])bdtool[ \t]+') {
                throw "${location}：bdtool 示例必须是一条独立命令，不能含提示符或前缀。"
            }
        } elseif ($line -match '^bdtool[ \t]+') {
            ConvertFrom-SkillCommand $line $location
        } else {
            foreach ($span in [regex]::Matches($line, '(?<ticks>`+)(?<value>[^`\r\n]+)\k<ticks>(?!`)')) {
                $value = $span.Groups['value'].Value.Trim()
                if ($value -match '^bdtool[ \t]+') { ConvertFrom-SkillCommand $value $location }
                elseif ($value -match '(^|[^\w.-])bdtool[ \t]+') { throw "${location}：未识别的行内 bdtool 示例。" }
            }
        }
    }
    if ($fence) { throw "${RelativePath}：代码围栏未闭合。" }
}

# CLI 只接受严格 JSON；补充检测重复对象键，避免 Schema 校验时被解析器静默折叠。
function Assert-UniqueJsonKeys([System.Text.Json.JsonElement]$Element) {
    if ($Element.ValueKind -eq 'Object') {
        $keys = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($member in $Element.EnumerateObject()) {
            if (!$keys.Add($member.Name)) { throw "JSON 存在重复字段：$($member.Name)" }
            Assert-UniqueJsonKeys $member.Value
        }
    } elseif ($Element.ValueKind -eq 'Array') {
        foreach ($child in $Element.EnumerateArray()) { Assert-UniqueJsonKeys $child }
    }
}

function Assert-JsonObject([string]$Json) {
    $document = [System.Text.Json.JsonDocument]::Parse($Json)
    try {
        if ($document.RootElement.ValueKind -ne 'Object') { throw '期望 JSON 对象。' }
        Assert-UniqueJsonKeys $document.RootElement
    } finally { $document.Dispose() }
}

# 唯一的进程边界只重建以下查询。即使示例或目录去掉写操作标记，也不能使其在这里运行。
function Invoke-Query([string]$Route, [string]$Target = '', [string]$InputJson = '{}') {
    $arguments = switch -CaseSensitive ($Route) {
        'doctor' { 'doctor' }
        'context' { 'context' }
        'operations.list' { 'operations'; 'list' }
        'operations.describe' {
            if ($Target -cnotmatch "^$operationIdPattern$") { throw '非法操作 ID。' }
            'operations'; 'describe'; $Target
        }
        { $_ -cin 'capabilities.list', 'capabilities.describe' } { 'run'; $Route; '--input-json'; $InputJson }
        default { throw "禁止执行未明确批准的查询：$Route" }
    }
    $start = [Diagnostics.ProcessStartInfo]::new($executable)
    $start.WorkingDirectory = $project
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = $start.StandardErrorEncoding = [Text.Encoding]::UTF8
    $start.CreateNoWindow = $true
    foreach ($key in @($start.Environment.Keys)) {
        if ($key -like 'BDTOOL_*') { $null = $start.Environment.Remove($key) }
    }
    foreach ($key in 'TEMP', 'TMP', 'TMPDIR') { $start.Environment[$key] = $project }
    $start.Environment['DOTNET_EnableDiagnostics'] = '0'
    # 显式指定不存在的 unity-cli，防止沿祖先或 PATH 发现真实 Editor Provider。
    $isolation = '--json', '--project', $project, '--editor-provider', 'akio', '--unity-cli', $absentUnityCli
    foreach ($arg in $launcherPrefix + @($arguments) + $isolation) { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    $invocations[$Route] = 1 + $invocations[$Route]
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(30000)) { $process.Kill($true); throw "$Route 查询超时。" }
        $output = $stdout.GetAwaiter().GetResult()
        $diagnostics = $stderr.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) { throw "$Route $Target 退出码 $($process.ExitCode)：$output $diagnostics" }
        Assert-JsonObject $output
        $reply = ConvertFrom-Json -InputObject $output -AsHashtable
        if ($reply.status -cne 'completed' -or @($reply.errors).Count -ne 0 -or @($reply.changedAssets).Count -ne 0) {
            throw "$Route $Target 没有返回无资产变更的完成信封。"
        }
        return @{ value = $reply; json = $output }
    } finally { $process.Dispose() }
}

# 详情必须来自本轮同一 CLI，并与实时列表的操作身份、副作用和可用性一致。
function Get-OperationDetail([string]$Id) {
    if (!$catalog.ContainsKey($Id)) { throw "当前 CLI 目录没有固定示例的操作 '$Id'。" }
    if (!$details.ContainsKey($Id)) {
        $description = Invoke-Query 'operations.describe' $Id
        $detail = $description.value.data.operation
        $summary = $catalog[$Id]
        if ($detail.id -cne $Id -or $detail.effect -cne $summary.effect -or
            $detail.availability -cne 'available' -or $summary.availability -cne 'available' -or
            $detail.implemented -ne $true -or $summary.implemented -ne $true) {
            throw "操作 '$Id' 的目录与详情不一致，或不是当前构建中已实现的可用操作。"
        }
        Assert-JsonObject $detail.inputSchemaJson
        Assert-JsonObject $detail.resultSchemaJson
        $details.Add($Id, $description)
    }
    return $details[$Id]
}

$cliFullPath = [IO.Path]::GetFullPath($CliPath, (Get-Location).ProviderPath)
$scratchFullPath = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ScratchRoot, (Get-Location).ProviderPath))
if (!(Test-UnderRoot $scratchFullPath $testArea)) { throw 'ScratchRoot 必须位于 M7TestArea 内。' }
if (!(Test-UnderRoot $cliFullPath $repo) -and !(Test-UnderRoot $cliFullPath $testArea)) {
    throw 'CliPath 必须位于源码仓库或 M7TestArea 内。'
}
$null = Get-PlainItem $scratchFullPath $true
$cli = Get-PlainItem $cliFullPath $false
if ($cli.Name -notin 'bdtool.dll', 'bdtool.exe') { throw 'CliPath 必须显式指向 bdtool.dll 或 bdtool.exe。' }
$launcherPrefix = @()
$executable = $cli.FullName
if ($cli.Extension -eq '.dll') {
    $executable = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
    $launcherPrefix = @($cli.FullName)
}

$examples = [Collections.Generic.List[object]]::new()
$fileCount = $markdownCount = 0
foreach ($name in $skillNames) {
    $sourceFiles = Get-SkillInventory (Join-Path $repo "skills/$name")
    $bundledFiles = Get-SkillInventory (Join-Path $cli.DirectoryName "skills/$name")
    if (!$sourceFiles.ContainsKey('SKILL.md') -or !$bundledFiles.ContainsKey('SKILL.md')) { throw "$name 缺少 SKILL.md。" }
    foreach ($relative in $bundledFiles.Keys) {
        if (!$sourceFiles.ContainsKey($relative)) { throw "随包 Skill 含源码中不存在的文件：$name/$relative" }
    }
    foreach ($relative in ($sourceFiles.Keys | Sort-Object -CaseSensitive)) {
        $label = "$name/$relative"
        if (!$bundledFiles.ContainsKey($relative)) { throw "随包 Skill 缺少文件：$label" }
        if ((Get-FileHash -LiteralPath $sourceFiles[$relative]).Hash -cne (Get-FileHash -LiteralPath $bundledFiles[$relative]).Hash) {
            throw "随包 Skill 与源码字节不同：$label；请重新构建或发布 CLI。"
        }
        $fileCount++
        if ([IO.Path]::GetExtension($relative) -in '.md', '.markdown') {
            $markdownCount++
            foreach ($example in Find-SkillExamples $bundledFiles[$relative] $label) { $examples.Add($example) }
        }
    }
}
foreach ($required in 'system.doctor', 'project.context', 'operations.list', 'operations.describe', 'capabilities.list', 'capabilities.describe') {
    if ($required -cnotin $examples.id) { throw "随包 Skill 没有发现必要的入口或查询示例：$required" }
}

$project = (New-Item -ItemType Directory -Path (Join-Path $scratchFullPath ('packaged-skill-examples-' + [guid]::NewGuid().ToString('N')))).FullName
$absentUnityCli = Join-Path $project 'intentionally-absent-unity-cli.exe'
$invocations = [ordered]@{}
$list = Invoke-Query 'operations.list'
$catalog = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
$details = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
foreach ($operation in $list.value.data.operations) { $catalog.Add($operation.id, $operation) }

# 先完成所有命令的契约校验，再执行批准的实时查询；其他 run（包括写操作的 dry-run）一律不执行。
foreach ($example in $examples) {
    try {
        $descriptor = (Get-OperationDetail $example.id).value.data.operation
        Assert-JsonObject $example.inputJson
        if (!(Test-Json -Json $example.inputJson -Schema $descriptor.inputSchemaJson)) { throw '示例输入不符合 CLI Schema。' }
        if ($example.target) { $null = Get-OperationDetail $example.target }
        $live = $example.route -cne 'run' -or $example.id -cin 'capabilities.list', 'capabilities.describe'
        $example.check = switch -CaseSensitive ($descriptor.effect) {
            'read' { if ($live) { 'live-query' } else { 'read-contract' } }
            { $_ -cin 'editor-write', 'workspace-write' } { if ($live) { throw '实时查询不再声明为 read。' }; 'write-contract' }
            default { throw "未知操作副作用：$($descriptor.effect)" }
        }
        if ($live -and $example.dryRun) { throw '查询示例不能使用 --dry-run。' }
    } catch { throw "$($example.location) [$($example.id)]：$($_.Exception.Message)" }
}

foreach ($example in $examples) {
    if ($example.check -cne 'live-query') { continue }
    try {
        $result = switch -CaseSensitive ($example.route) {
            'operations.list' { $list }
            'operations.describe' { $details[$example.target] }
            'run' { Invoke-Query $example.id -InputJson $example.inputJson }
            default { Invoke-Query $example.route }
        }
        $resultSchema = $details[$example.id].value.data.operation.resultSchemaJson
        if (!(Test-Json -Json $result.json -Schema $resultSchema)) { throw 'CLI 查询结果不符合结果 Schema。' }
        if ($example.id -ceq 'capabilities.list' -and @($result.value.data.capabilities).Count -eq 0) {
            throw '固定能力查询未匹配任何注册表条目。'
        }
        if ($example.id -ceq 'capabilities.describe') {
            $requested = (ConvertFrom-Json -InputObject $example.inputJson -AsHashtable).capabilityId
            if ($result.value.data.capability.id -cne $requested -or !$result.value.data.capability.Contains('bindings')) {
                throw '能力详情没有返回预期 ID 或 Provider 绑定字段。'
            }
        }
        if ($example.id -ceq 'project.context') {
            $data = $result.value.data
            if ($data.projectPath -ine $project -or !$data.projectExists -or $data.editor.connected -or
                @($data.providers.id).Count -ne 1 -or $data.providers[0].id -cne 'local' -or
                $data.capabilities.capabilities.'workspace.read' -ne $true) {
                throw '隔离项目的本地 Provider、能力或 Editor 状态不符。'
            }
        }
    } catch { throw "$($example.location) [$($example.id)]：$($_.Exception.Message)" }
}

[ordered]@{
    status = 'passed'
    cliPath = $cli.FullName
    scratchProject = $project
    bundledFiles = $fileCount
    markdownFiles = $markdownCount
    describedOperations = @($details.Keys | Sort-Object)
    cliInvocations = $invocations
    examplesByCheck = [ordered]@{
        liveQuery = @($examples | Where-Object check -CEQ 'live-query').Count
        readContract = @($examples | Where-Object check -CEQ 'read-contract').Count
        writeContract = @($examples | Where-Object check -CEQ 'write-contract').Count
    }
    examples = @($examples | Select-Object location, id, target, check)
} | ConvertTo-Json -Depth 6

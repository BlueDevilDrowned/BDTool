#requires -Version 7.5
<#
.SYNOPSIS
在已启动的 E 盘隔离 Unity 6 工程验证 Akio 正向依赖的最小只读契约。
.DESCRIPTION
启动者必须显式将 Editor 的 UNITY_CLI_EDITORS_DIR 设为本轮 home/.unity-cli/editors，
并准备已导入的合成夹具。脚本不管理 Editor 生命周期、默认不写文件、不调用 BDTool；-VerifyPublic 另行核验 BDTool 及其 Activity。
仅支持已核对 Windows 路由的 Akio 0.19.1 CLI；不接受未知构建或其他桥接版本。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$UnityCli,
    [Parameter(Mandatory)][string]$Project,
    [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$EditorProcessId,
    [Parameter(Mandatory)][ValidateRange(1, 65535)][int]$Port,
    [switch]$VerifyPublic
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# 固定本地路径的每一段从盘根向下检查；先拒绝重解析点，再按该路径访问后代。
function Assert-PlainPath([string]$Path, [switch]$File) {
    $segments = $Path.Substring(3).Split('\')
    $current = $Path.Substring(0, 3)
    for ($i = -1; $i -lt $segments.Count; $i++) {
        if ($i -ge 0) { $current = [IO.Path]::Combine($current, $segments[$i]) }
        try { $attributes = [IO.File]::GetAttributes($current) }
        catch { throw '隔离路径检查失败：指定目录链或文件不存在、无法访问。' }
        $directory = ($attributes -band [IO.FileAttributes]::Directory) -ne 0
        $expectDirectory = -not ($File -and $i -eq $segments.Count - 1)
        if (($attributes -band [IO.FileAttributes]::ReparsePoint) -or $directory -ne $expectDirectory) {
            throw '隔离路径检查失败：存在重解析点或路径项类型不符。'
        }
    }
}

# 只接受启动器使用的普通 Windows 参数形式；不用子串查找，也不猜测转义或拼接引号。
function Read-EditorArguments([string]$CommandLine) {
    if ([string]::IsNullOrWhiteSpace($CommandLine) -or $CommandLine.Length -ge 32766 -or
        $CommandLine -match '[\x00-\x08\x0a-\x1f\x7f]') {
        throw '无法证明 Editor 绑定：Win32_Process 命令行缺失、疑似截断或格式异常。'
    }
    $tokens = [regex]::new('\G[ \t]*(?:"(?<quoted>[^"\r\n]*)(?<!\\)"|(?<plain>[^ \t"\r\n]+))(?=[ \t]|\z)')
    $offset = 0
    $previous = $null
    while ($offset -lt $CommandLine.Length) {
        if ($CommandLine.Substring($offset) -match '\A[ \t]+\z') { break }
        $token = $tokens.Match($CommandLine, $offset)
        if (-not $token.Success) { throw '无法证明 Editor 绑定：存在截断、未闭合引号或歧义参数。' }
        $offset += $token.Length
        $arg = $token.Groups['quoted']
        if (-not $arg.Success -and $offset -eq $CommandLine.Length -and $previous -ieq '-projectPath') {
            throw '无法证明 Editor 绑定：末尾未引号包裹的 -projectPath 值没有 token 终止符。'
        }
        $previous = if ($arg.Success) { $arg.Value } else { $token.Groups['plain'].Value }
        $previous
    }
}

# 拒绝重复/拼接的目标开关，并比较完整参数值。绝不将观测到的其他工程路径用于 I/O。
function Assert-EditorProject([string[]]$LaunchArguments, [string]$EditorExecutable, [string]$ExpectedProject) {
    if ($LaunchArguments.Count -lt 3 -or $LaunchArguments[0].Replace('/', '\') -ine $EditorExecutable) {
        throw '无法证明 Editor 绑定：启动参数中的可执行文件与 Win32_Process 不符。'
    }
    $index = -1
    for ($i = 1; $i -lt $LaunchArguments.Count; $i++) {
        if ($LaunchArguments[$i] -ieq '-projectPath' -and $index -eq -1) { $index = $i; continue }
        if ($LaunchArguments[$i] -match '\A[-/]+(?:project[-_]?path|createProject|openfile)') {
            throw '无法证明 Editor 绑定：存在重复、非标准或冲突的工程参数。'
        }
    }
    if ($index -lt 0 -or $index + 1 -ge $LaunchArguments.Count -or
        $LaunchArguments[$index + 1].Replace('/', '\') -ine $ExpectedProject) {
        throw '无法证明 Editor 绑定：-projectPath 缺失、截断或不等于本轮隔离工程。'
    }
}

# 先拒绝重复字段，且保留 JSON 字符串/布尔/数组的实际类型，避免 PowerShell 隐式转换或拆空数组。
function Read-JsonObject([string]$Text) {
    $settings = [Newtonsoft.Json.Linq.JsonLoadSettings]::new()
    $settings.DuplicatePropertyNameHandling = [Newtonsoft.Json.Linq.DuplicatePropertyNameHandling]::Error
    [void][Newtonsoft.Json.Linq.JObject]::Parse($Text, $settings)
    ConvertFrom-Json -InputObject $Text -AsHashtable -NoEnumerate -Depth 64 -DateKind String
}

# 校验本轮 Editor 自报的实际工程与 TCP 监听。创建时间固定 PID 身份；注册凭据不进入输出。
function Get-VerifiedEditorBinding {
    Assert-PlainPath $projectPath
    Assert-PlainPath $fixtureDirectory
    Assert-PlainPath $cliPath -File
    Assert-PlainPath $authFile -File
    try {
        $processes = @(Get-CimInstance -Namespace root/cimv2 -ClassName Win32_Process `
            -Filter "ProcessId = $EditorProcessId" -Property ProcessId, Name, ExecutablePath, CommandLine, CreationDate)
    } catch { throw '无法证明 Editor 绑定：读取 Win32_Process 失败。' }
    if ($processes.Count -ne 1 -or $processes[0].ProcessId -ne $EditorProcessId -or
        $processes[0].Name -ine 'Unity.exe' -or -not $processes[0].ExecutablePath -or
        [IO.Path]::GetFileName($processes[0].ExecutablePath) -ine 'Unity.exe' -or
        $processes[0].CreationDate -isnot [datetime]) {
        throw '无法证明 Editor 绑定：指定 PID 不对应可核实的 Unity.exe。'
    }
    $process = $processes[0]
    $launchArgs = @(Read-EditorArguments $process.CommandLine)
    Assert-EditorProject $launchArgs $process.ExecutablePath $projectPath
    try {
        $lock = Read-JsonObject ([IO.File]::ReadAllText($authFile))
        $validLock = $lock['schemaVersion'] -is [long] -and $lock['schemaVersion'] -eq 1 -and
            $lock['pid'] -is [long] -and $lock['pid'] -eq $EditorProcessId -and
            $lock['port'] -is [long] -and $lock['port'] -eq $Port -and
            $lock['host'] -is [string] -and $lock['host'] -ceq '127.0.0.1' -and
            $lock['projectPath'] -is [string] -and $lock['projectPath'].Replace('/', '\') -ieq $projectPath -and
            $lock['state'] -is [string] -and $lock['state'] -ceq 'ready' -and
            $lock['unityVersion'] -is [string] -and $lock['unityVersion'] -cmatch '\A6000\.' -and
            $lock['bridgeVersion'] -is [string] -and $lock['bridgeVersion'] -ceq '0.19.1' -and
            $lock['authToken'] -is [string] -and
            -not [string]::IsNullOrWhiteSpace($lock['authToken'])
    } catch { throw '无法证明 Editor 绑定：本轮 Akio 注册文件不可读或结构异常。' }
    if (-not $validLock) { throw '无法证明 Editor 绑定：Akio 注册文件的工程、实例、版本或凭据不符。' }
    try { $listeners = @(Get-NetTCPConnection -State Listen -LocalPort $Port) }
    catch { throw '无法证明 Editor 绑定：无法枚举指定端口的监听。' }
    $ipv4 = 0
    foreach ($listener in $listeners) {
        if ($listener.OwningProcess -ne $EditorProcessId -or $listener.LocalPort -ne $Port -or
            $listener.LocalAddress -cnotin @('127.0.0.1', '::1')) {
            throw '拒绝连接：指定端口存在非回环地址或其他 PID 的监听。'
        }
        if ($listener.LocalAddress -ceq '127.0.0.1') { $ipv4++ }
    }
    if ($ipv4 -ne 1) { throw '拒绝连接：没有唯一、可归属的 127.0.0.1 监听。' }
    $process.CreationDate.ToUniversalTime().Ticks
}

# 使用固定命令和已核对的 CLI。两个设置分别阻断已有 unityd 与自动启动；不探测其他端口。
function Invoke-AkioCli([string]$Phase, [string]$Payload) {
    $verb = if ($Phase -ceq 'schema') { 'schema' } else { 'call' }
    $start = [Diagnostics.ProcessStartInfo]::new($cliPath)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $start.StandardErrorEncoding = [Text.Encoding]::UTF8
    $start.WorkingDirectory = $projectPath
    foreach ($name in @($start.Environment.Keys)) {
        if ($name -match '\A(?:UNITY_|RUST_|(?:HTTP|HTTPS|ALL|NO)_PROXY\z)') { [void]$start.Environment.Remove($name) }
    }
    foreach ($name in 'TEMP', 'TMP', 'USERPROFILE', 'HOME', 'LOCALAPPDATA', 'APPDATA') {
        $start.Environment[$name] = $runDirectory
    }
    $start.Environment['UNITY_CLI_NO_AUTO_UPDATE'] = '1'
    $start.Environment['UNITY_CLI_UNITYD_PORT'] = '0'        # 解析在 TcpStream::connect 前就失败。
    $start.Environment['UNITY_CLI_TOOLS_ROOT'] = $cliPath   # 普通文件下不能创建 run/unityd/startup.lock。
    $start.Environment['UNITY_CLI_CACHE_ROOT'] = $cliPath
    $start.Environment['UNITY_CLI_EDITORS_DIR'] = $authDirectory
    $start.Environment['UNITY_CLI_AUTH_TOKEN_FILE'] = $authFile # 不扫描默认注册目录或回退凭据。
    foreach ($argument in @('--output', 'json', '--host', '127.0.0.1', '--port',
            $Port.ToString([Globalization.CultureInfo]::InvariantCulture), '--project-path', $projectPath,
            '--timeout-ms', '10000', 'tool', $verb, $toolName)) {
        $start.ArgumentList.Add($argument)
    }
    if ($verb -ceq 'call') { $start.ArgumentList.Add('--json'); $start.ArgumentList.Add($Payload) }

    # 进程、认证文件和端口的观测不是原子操作；在启动前尽量靠近复核，收件后再拒绝换绑的证据。
    $before = Get-VerifiedEditorBinding
    if ($before -ne $editorIdentity) { throw '拒绝执行：Editor PID 已复用或实例已更换。' }
    try { $child = [Diagnostics.Process]::Start($start) }
    catch { throw "Akio [$Phase] 无法启动已核对的 CLI。" }
    try {
        $stdout = $child.StandardOutput.ReadToEndAsync()
        $stderr = $child.StandardError.ReadToEndAsync()
        if (-not $child.WaitForExit(45000)) {
            try { $child.Kill() } catch { }
            throw 'CLI 超时。'
        }
        if (-not [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($stdout, $stderr), 2000)) {
            throw 'CLI 输出流未关闭。'
        }
        $exitCode = $child.ExitCode
        $packet = Read-JsonObject $stdout.Result
    } catch { throw "Akio [$Phase] 进程超时、输出不可读或未返回有效 JSON；未保存原始输出。" }
    finally { $child.Dispose() }
    if ((Get-VerifiedEditorBinding) -ne $before) { throw '丢弃响应：Editor PID 已复用或实例已更换。' }
    if ($packet['command'] -isnot [string] -or $packet['command'] -cne "tool $verb $toolName" -or
        $packet['success'] -isnot [bool] -or $packet['data'] -isnot [System.Collections.IDictionary] -or
        $packet['errors'] -isnot [array] -or $packet['warnings'] -isnot [array]) {
        throw "Akio [$Phase] CLI 信封不兼容；不猜测结果。"
    }
    [pscustomobject]@{
        ExitCode = $exitCode
        OuterSuccess = $packet['success']
        Errors = $packet['errors']
        Data = $packet['data']
    }
}

# 非空 error、失败标志与错误状态都不是合法空页，即使 CLI 的外层成功。
function Test-InnerFailure([System.Collections.IDictionary]$Data) {
    $null -ne $Data['error'] -or ($Data['success'] -is [bool] -and -not $Data['success']) -or
        ($Data['status'] -is [string] -and $Data['status'] -ieq 'error')
}

# 仅接受固定目标/模式/集合。Akio 0.19.1 的 depth=2 意为间接，不表示一般图的精确深度。
function Assert-DependencyResult($Response, $Case) {
    $data = $Response.Data
    $outerOk = $Response.ExitCode -eq 0 -and $Response.OuterSuccess -and $Response.Errors.Count -eq 0
    if ($Case.Mode -ceq 'missing') {
        $outerRejected = $Response.ExitCode -eq 6 -and -not $Response.OuterSuccess -and
            $Response.Errors.Count -eq 1 -and $Response.Errors[0] -is [System.Collections.IDictionary] -and
            $Response.Errors[0]['code'] -is [string] -and $Response.Errors[0]['code'] -ceq 'OPERATION_FAILED'
        # 该版本缺失分支只回显精确目标的错误，不回 action/recursive；模式由固定请求证明。
        if (-not ($outerOk -or $outerRejected) -or $data.psbase.Count -ne 1 -or
            $data['error'] -isnot [string] -or $data['error'] -cne "Asset not found: $($Case.Asset)") {
            throw 'Akio [missing] 未按契约拒绝指定缺失资产；不能当成合法空页。'
        }
        return [ordered]@{ mode = $Case.Mode; outcome = 'target_not_found'; cliExit = $Response.ExitCode; outerSuccess = $Response.OuterSuccess }
    }
    if (Test-InnerFailure $data) { throw "Akio [$($Case.Mode)] 拒绝了成功用例；内层错误不是依赖页。" }
    if (-not $outerOk -or $data['success'] -isnot [bool] -or -not $data['success'] -or
        $data['action'] -isnot [string] -or $data['action'] -cne 'get_dependencies' -or
        $data['assetPath'] -isnot [string] -or $data['assetPath'] -cne $Case.Asset -or
        $data['recursive'] -isnot [bool] -or $data['recursive'] -ne $Case.Recursive -or
        $data['dependencies'] -isnot [array] -or $data['count'] -isnot [long] -or
        $data['count'] -ne $data['dependencies'].Count -or $data['count'] -ne $Case.Expected.Count -or
        $data['maxDepth'] -isnot [long] -or $data['maxDepth'] -ne $Case.MaxDepth) {
        throw "Akio [$($Case.Mode)] 成功标志、目标、模式、集合结构或计数不符。"
    }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($item in $data['dependencies']) {
        if ($item -isnot [System.Collections.IDictionary] -or $item['path'] -isnot [string] -or
            $item['path'] -cnotin $Case.Expected.Keys -or -not $seen.Add($item['path']) -or
            $item['type'] -isnot [string] -or $item['type'] -cne 'GameObject' -or
            $item['isDirectDependency'] -isnot [bool] -or
            $item['depth'] -isnot [long] -or $item['depth'] -ne $Case.Expected[$item['path']] -or
            $item['isDirectDependency'] -ne ($item['depth'] -eq 1)) {
            throw "Akio [$($Case.Mode)] 依赖包含异常、重复或未预期的条目。"
        }
    }
    # 摘要只输出已确认匹配的白名单路径；不表示上游顺序或 ADR 的公共排序/裁剪已经通过。
    [ordered]@{ mode = $Case.Mode; outcome = 'matched'; count = $seen.Count; dependencies = @($Case.Expected.Keys) }
}

if (-not $IsWindows) { throw '本门禁仅支持 Windows。' }
$projectPath = $Project.Replace('/', '\')
if ($projectPath -notmatch '\AE:\\AI\\BDTools\\M7TestArea\\p1-akio-dependency\\[a-f0-9]{32}\\UnityProject\z') {
    throw '拒绝执行：-Project 不在 E 盘允许的 P1 隔离目录形态内。'
}
$cliPath = $UnityCli.Replace('/', '\')
if ($cliPath -notmatch '\AE:\\(?:[^\\:*?"<>|\x00-\x1f]+\\)*unity-cli\.exe\z' -or
    $cliPath -match '[. ](?:\\|\z)') {
    throw '拒绝执行：-UnityCli 必须为 E 盘规范的绝对 unity-cli.exe 路径。'
}
$runDirectory = [IO.Path]::GetDirectoryName($projectPath)
$fixtureDirectory = [IO.Path]::Combine($projectPath, 'Assets', 'P1DependencyFixture')
$authDirectory = [IO.Path]::Combine($runDirectory, 'home', '.unity-cli', 'editors')
$authFile = [IO.Path]::Combine($authDirectory, "$EditorProcessId.json")
$toolName = 'analyze_asset_dependencies'
$prefix = 'Assets/P1DependencyFixture'
$mid = "$prefix/Middle.prefab"
$end = "$prefix/End.prefab"
$cases = @(
    @{ Mode = 'direct'; Asset = "$prefix/Root.prefab"; Recursive = $false; Expected = [ordered]@{ $mid = 1 }; MaxDepth = 1 },
    @{ Mode = 'transitive'; Asset = "$prefix/Root.prefab"; Recursive = $true; Expected = [ordered]@{ $end = 2; $mid = 1 }; MaxDepth = 2 },
    @{ Mode = 'leaf'; Asset = "$prefix/IndependentLeaf.txt"; Recursive = $true; Expected = [ordered]@{}; MaxDepth = 1 },
    @{ Mode = 'missing'; Asset = "$prefix/Missing.asset"; Recursive = $false }
)
foreach ($case in $cases) {
    $case.Payload = ConvertTo-Json -Compress -InputObject ([ordered]@{
        action = 'get_dependencies'; assetPath = $case.Asset; recursive = $case.Recursive
    })
}

# 只对已核对的 Windows 构建依赖 unityd 的失败回退语义；持有只读共享句柄，防止中途换写 CLI。
Assert-PlainPath $cliPath -File
try { $cliFile = [IO.File]::Open($cliPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read) }
catch { throw '拒绝执行：无法锁定本轮 CLI 二进制。' }
try {
    $knownCliSha256 = 'A5AC6DD4D285907D5A331975AB3CCA0BEF9FB6440345067E4290A3D569F9C142'
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($cliFile)) -cne $knownCliSha256) {
        throw '拒绝执行：CLI SHA-256 未获本门禁认可，无法排除其他路由或自更新。'
    }
    $editorIdentity = Get-VerifiedEditorBinding
    foreach ($file in 'Root.prefab', 'Middle.prefab', 'End.prefab', 'IndependentLeaf.txt') {
        Assert-PlainPath ([IO.Path]::Combine($fixtureDirectory, $file)) -File
    }
    foreach ($file in 'Missing.asset', 'Missing.asset.meta') {
        $exists = $true
        try { [void][IO.File]::GetAttributes([IO.Path]::Combine($fixtureDirectory, $file)) }
        catch [IO.FileNotFoundException] { $exists = $false }
        catch { throw '无法证明缺失夹具在磁盘上不存在。' }
        if ($exists) { throw '拒绝执行：缺失用例的资产或 .meta 实际存在。' }
    }

    $schema = Invoke-AkioCli 'schema'
    $spec = $schema.Data
    if ($schema.ExitCode -ne 0 -or -not $schema.OuterSuccess -or $schema.Errors.Count -ne 0 -or
        (Test-InnerFailure $spec) -or $spec['name'] -isnot [string] -or $spec['name'] -cne $toolName -or
        $spec['mutating'] -isnot [bool] -or $spec['mutating'] -or
        $spec['source'] -isnot [string] -or $spec['source'] -cne 'builtin' -or
        $spec['executor'] -isnot [string] -or $spec['executor'] -cne 'remote' -or
        $spec['params_schema'] -isnot [System.Collections.IDictionary]) {
        throw '拒绝发送 tool call：schema 不兼容，未声明同名、明确只读的内建远程工具。'
    }
    try {
        $parameterSchema = ConvertTo-Json -InputObject $spec['params_schema'] -Depth 64 -Compress
        # 固定版本的参数 schema 是内联的；拒绝引用或其他 $ 关键字，不加载外部 schema。
        if ($parameterSchema -cmatch '"\$') { throw 'Schema 必须为内联声明。' }
        foreach ($case in $cases) {
            if (-not (Test-Json -Json $case.Payload -Schema $parameterSchema)) { throw '固定负载不合规。' }
        }
    } catch { throw '拒绝发送 tool call：schema 不接受全部固定 get_dependencies 负载，未更改门禁。' }

    $observations = foreach ($case in $cases) {
        $response = Invoke-AkioCli $case.Mode $case.Payload
        Assert-DependencyResult $response $case
    }
    [ordered]@{
        verdict = 'passed'; tool = $toolName; action = 'get_dependencies'; schema = 'cli_builtin_read_only'
        binding = 'isolated_unity6_akio_0.19.1_ipv4_loopback'
        coverage = 'provider_loadable_dependencies_only'; cases = @($observations)
    } | ConvertTo-Json -Depth 6
    if ($VerifyPublic) {
        . "$PSScriptRoot/PublicAssetDependencyChecks.ps1"
        Test-PublicAssetDependencies
    }
} finally { $cliFile.Dispose() }

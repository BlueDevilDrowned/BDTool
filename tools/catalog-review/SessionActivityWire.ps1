# 仅由 Test-IsolatedSessionActivity.ps1 加载；所有宿主都从清空的子进程环境启动。
function New-SessionHostStart([string]$Dll, [string]$Project, [string[]]$Arguments, [bool]$Stdio) {
    Assert-SessionTarget $Project
    Assert-IsolatedProbePath $Dll -File
    $si = [Diagnostics.ProcessStartInfo]::new($dotnet)
    $si.UseShellExecute = $false; $si.CreateNoWindow = $true; $si.WorkingDirectory = $Project
    $si.RedirectStandardInput = $Stdio; $si.RedirectStandardOutput = $true; $si.RedirectStandardError = $true
    $utf8 = [Text.UTF8Encoding]::new($false, $true)
    if ($Stdio) { $si.StandardInputEncoding = $utf8 }
    $si.StandardOutputEncoding = $utf8; $si.StandardErrorEncoding = $utf8
    foreach ($arg in (@($Dll) + $Arguments)) { $si.ArgumentList.Add($arg) }
    $si.Environment.Clear()
    foreach ($key in 'SystemRoot','WINDIR','OS','PROCESSOR_ARCHITECTURE') {
        $value = [Environment]::GetEnvironmentVariable($key)
        if ($value) { $si.Environment[$key] = $value }
    }
    $si.Environment['PATH'] = [IO.Path]::GetDirectoryName($dotnet)
    foreach ($key in 'TEMP','TMP','TMPDIR') { $si.Environment[$key] = $tempDir }
    foreach ($key in 'HOME','USERPROFILE','APPDATA','LOCALAPPDATA','DOTNET_CLI_HOME') { $si.Environment[$key] = $privateHome }
    $si.Environment['NUGET_PACKAGES'] = Join-Path $privateHome '.nuget/packages'
    $si.Environment['DOTNET_NOLOGO'] = '1'
    $si.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $si.Environment['DOTNET_EnableDiagnostics'] = '0'
    $si.Environment['BDTOOL_UNITY_CLI_PATH'] = $noEditor
    # 清空继承已经移除所有 BDTOOL_*；显式禁用可选的 Prefab 审核绑定以记录不变量。
    foreach ($key in 'PROJECT','ROOT','EDITOR','EDITOR_SHA256') { $si.Environment["BDTOOL_PREFAB_REVIEW_$key"] = '' }
    $si
}

# 只回收本脚本直接启动的进程；成功路径另行验证 EOF 退出。
function Stop-SessionHost($Process) {
    try {
        if (!$Process.HasExited) {
            try { $Process.Kill() } catch [InvalidOperationException] { if (!$Process.HasExited) { throw } }
            Confirm-Session ($Process.WaitForExit(5000)) '子进程未退出'
        }
    } finally { $Process.Dispose() }
}

# 按连接编号发帧。总时限不能被通知延长；不把响应帧或 stderr 写到控制台。
function Invoke-SessionRpc($Session, [string]$Method, [hashtable]$Parameters, [switch]$Notification) {
    Assert-SessionTarget $Session.Project
    $process = $Session.Process
    Confirm-Session (!$process.HasExited) 'stdio 宿主提前退出'
    $msg = @{ jsonrpc='2.0'; method=$Method; params=$Parameters }
    if (!$Notification) { $Session.NextId++; $msg['id'] = $Session.NextId }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try {
        $null = $process.StandardInput.WriteLineAsync((ConvertTo-Json -InputObject $msg -Compress -Depth 20)).WaitAsync($ioTimeout).GetAwaiter().GetResult()
        $null = $process.StandardInput.FlushAsync().WaitAsync($ioTimeout).GetAwaiter().GetResult()
    } catch { throw "写入 stdio 帧失败：$Method" }
    if ($Notification) { return }
    while ($true) {
        $left = $ioTimeout - $watch.Elapsed
        Confirm-Session ($left.TotalMilliseconds -gt 0) "等待 stdio 响应超时：$Method"
        try {
            $line = $process.StandardOutput.ReadLineAsync().WaitAsync($left).GetAwaiter().GetResult()
            $frame = Read-JsonObject $line
        } catch { throw "stdio 响应缺失或非有效 JSON 对象：$Method" }
        Confirm-Session ($frame['jsonrpc'] -ceq '2.0') '非 JSON-RPC 2.0 帧'
        if (!$frame.Contains('id')) {
            Confirm-Session ($frame['method'] -is [string] -and $frame['method'].StartsWith('notifications/', [StringComparison]::Ordinal)) '收到未请求的 stdio 帧'
            continue
        }
        Confirm-Session ($frame['id'] -is [long] -and $frame['id'] -eq $Session.NextId -and
            ($frame.Contains('result') -xor $frame.Contains('error'))) "stdio 响应 ID 或信封不符：$Method"
        return $frame
    }
}

# 成功和错误都检查线上信封；正例不允许把协议错误转换成空资源。
function Get-SessionRpcResult($Frame, [string]$Label) {
    Confirm-Session ($Frame.Contains('result') -and $Frame['result'] -is [System.Collections.IDictionary]) "$Label 未返回结果对象"
    $Frame['result']
}

# 错误码取自 JSON-RPC error，不从业务信封或自由文本猜测；检查协议错误的所有对外字段。
function Get-SessionRpcError($Frame, [string]$Uri, [string]$Label) {
    $errorBody = $Frame['error']
    Confirm-Session ($errorBody -is [System.Collections.IDictionary] -and $errorBody['code'] -is [long] -and
        $errorBody['message'] -is [string] -and ![string]::IsNullOrWhiteSpace($errorBody['message'])) "$Label 未返回 JSON-RPC 错误"
    $serialized = ConvertTo-Json -InputObject $errorBody -Compress -Depth 64
    # 检查原始及百分号解码表示；不打印被拒 URI、审计文件名或底层错误。
    for ($i = 0; $i -lt 3; $i++) {
        Confirm-Session ($serialized -notmatch '(?i)([a-z]:[\\/]|(?:bdtool|file)\s*:(?:[\\/]|%2f)|\.bdtool|[0-9a-f]{32}\.json|\\{2,}[^\\/\s"]+[\\/]+[^\\/\s"]+)' -and
            (!$Uri -or !$serialized.Contains($Uri, [StringComparison]::OrdinalIgnoreCase))) "$Label 错误泄漏 URI 或路径"
        $serialized = [Uri]::UnescapeDataString($serialized)
    }
    $errorBody['code']
}

# 兼容显式 InvalidParams 或此固定握手可用的旧版 missing；同一轮所有不可见分支必须一致。
function Assert-SessionResourceError($Session, [string]$Uri, [string]$Label, [switch]$Corrupt) {
    $frame = Invoke-SessionRpc $Session 'resources/read' @{uri=$Uri}
    $code = Get-SessionRpcError $frame $Uri $Label
    if ($Corrupt) {
        Confirm-Session ($code -eq -32603) "$Label 应为 InternalError"
        return
    }
    Confirm-Session ($code -eq -32602 -or ($Session.Protocol -ceq '2025-11-25' -and $code -eq -32002)) "$Label 应为 InvalidParams 或协商的 missing 错误"
    if ($null -eq $missingCode.Value) { $missingCode.Value = $code }
    Confirm-Session ($code -eq $missingCode.Value) "$Label 的不可见错误与同一协议的基线不一致"
}

# 一个连接对应一个真正的 stdio 子进程，握手时固定和校验协议版本。
function Start-SessionMcp([string]$Project, [switch]$Unbound) {
    $arguments = @('serve','--editor-provider','akio')
    if (!$Unbound) { $arguments += @('--project',$Project) }
    $si = New-SessionHostStart $build.mcp $Project $arguments $true
    $process = [Diagnostics.Process]::Start($si)
    try {
        $session = @{ NextId = 0; Project = $Project; Process = $process; Stderr = $process.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null); Protocol = '2025-11-25' }
        $init = Get-SessionRpcResult (Invoke-SessionRpc $session 'initialize' @{
            protocolVersion=$session.Protocol; capabilities=@{}; clientInfo=@{name='bdtool-session-activity-review';version='1'}
        }) 'initialize'
        Confirm-Session ($init['protocolVersion'] -ceq $session.Protocol -and
            $init['serverInfo']['name'] -ceq 'BDTool' -and $init['capabilities']['resources'] -is [System.Collections.IDictionary]) '握手版本、宿主身份或资源能力不符'
        Invoke-SessionRpc $session 'notifications/initialized' @{} -Notification
        return $session
    } catch { Stop-SessionHost $process; throw }
}

# 正常关闭时排空管道并验证退出；失败分支的 finally 仍会回收所有直系子进程。
function Complete-SessionMcp($Session) {
    $Session.Process.StandardInput.Close()
    $stdout = $Session.Process.StandardOutput.ReadToEndAsync()
    Confirm-Session ($Session.Process.WaitForExit(6500) -and $Session.Process.ExitCode -eq 0) 'MCP EOF 后未正常退出'
    try {
        $null = $stdout.WaitAsync($ioTimeout).GetAwaiter().GetResult()
        $null = $Session.Stderr.WaitAsync($ioTimeout).GetAwaiter().GetResult()
    } catch { throw '退出后无法排空 MCP 管道' }
}

# 使用同一启动保护执行 CLI；只在内存消费 JSON，不记录原始 stdout / stderr。
function Invoke-SessionCli([string]$Project, [string[]]$Arguments, [int]$ExpectedExit = 0) {
    $si = New-SessionHostStart $build.cli $Project ($Arguments + @('--project',$Project,'--json')) $false
    $process = [Diagnostics.Process]::Start($si)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync(); $stderr = $process.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
        Confirm-Session ($process.WaitForExit(60000) -and $process.ExitCode -eq $ExpectedExit) 'CLI 未在时限内返回预期退出码'
        try {
            $null = $stderr.WaitAsync($ioTimeout).GetAwaiter().GetResult()
            Read-JsonObject ($stdout.WaitAsync($ioTimeout).GetAwaiter().GetResult())
        } catch { throw 'CLI 响应不是有效 JSON 对象' }
    } finally { Stop-SessionHost $process }
}

# 严格消费发现页：不把静态 URIs 当模板，也不以重复或缺失的游标结束分页。
function Get-SessionDiscovery($Session, [string]$Method, [string]$Field) {
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $query = @{}
    for ($page = 0; $page -lt 64; $page++) {
        $result = Get-SessionRpcResult (Invoke-SessionRpc $Session $Method $query) $Method
        Confirm-Session ($result[$Field] -is [array]) "$Method 缺少发现数组"
        foreach ($item in $result[$Field]) {
            Confirm-Session ($item -is [System.Collections.IDictionary]) "$Method 发现条目不是对象"
            $item
        }
        $next = $result['nextCursor']
        if ($null -eq $next) { return }
        Confirm-Session ($next -is [string] -and ![string]::IsNullOrWhiteSpace($next) -and $seen.Add($next)) "$Method 分页游标无效"
        $query = @{cursor=$next}
    }
    throw '发现页数超过验收上限'
}

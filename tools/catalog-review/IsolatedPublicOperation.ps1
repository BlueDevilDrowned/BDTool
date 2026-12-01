# 公共宿主使用子进程环境，不污染调用方；路由或临时目录只由本轮配置决定。
function New-IsolatedHostStart([string]$Executable, [string]$Project, [string]$RunDirectory, [hashtable]$Environment = @{}) {
    $si = [Diagnostics.ProcessStartInfo]::new($Executable)
    $si.UseShellExecute=$false; $si.CreateNoWindow=$true; $si.WindowStyle='Hidden'; $si.WorkingDirectory=$Project
    foreach ($key in @($si.Environment.Keys)) {
        if ($key -match '^(?:BDTOOL_|UNITY_|RUST_|(?:HTTP|HTTPS|ALL|NO)_PROXY$)') { [void]$si.Environment.Remove($key) }
    }
    foreach ($key in 'TEMP','TMP','USERPROFILE','HOME','LOCALAPPDATA','APPDATA','DOTNET_CLI_HOME') { $si.Environment[$key]=$RunDirectory }
    $si.Environment['NO_PROXY']='127.0.0.1,localhost,::1'
    foreach ($name in 'DOTNET_STARTUP_HOOKS','DOTNET_ADDITIONAL_DEPS','DOTNET_SHARED_STORE','CORECLR_ENABLE_PROFILING','CORECLR_PROFILER','CORECLR_PROFILER_PATH') {
        [void]$si.Environment.Remove($name)
    }
    foreach ($kv in $Environment.GetEnumerator()) { $si.Environment[$kv.Key]=$kv.Value }
    $si
}

# 保持与既有依赖验收的路由隔离一致：禁止复用 unityd、自更新及全局凭据目录。
function New-IsolatedAkioEnvironment([string]$CliPath, [int]$Port, [string]$AuthDirectory, [string]$AuthFile) {
    @{
        UNITY_CLI_NO_AUTO_UPDATE='1'; UNITY_CLI_UNITYD_PORT='0'; UNITY_CLI_CACHE_ROOT=$CliPath; UNITY_CLI_TOOLS_ROOT=$CliPath
        UNITY_CLI_HOST='127.0.0.1'; UNITY_CLI_PORT=[string]$Port; UNITY_CLI_EDITORS_DIR=$AuthDirectory
        UNITY_CLI_AUTH_TOKEN_FILE=$AuthFile; BDTOOL_UNITY_CLI_PATH=$CliPath
    }
}

# 发送一帧，按 ID 匹配响应。总时限不随不带 ID 的通知刷新，也不输出原始帧。
function Invoke-IsolatedMcpFrame($Process, [hashtable]$Message, [scriptblock]$AssertTarget) {
    & $AssertTarget
    $Message['jsonrpc']='2.0'
    $Process.StandardInput.WriteLine(($Message | ConvertTo-Json -Depth 12 -Compress))
    $Process.StandardInput.Flush()
    if (!$Message.ContainsKey('id')) { return }
    $deadline=[DateTimeOffset]::UtcNow.AddSeconds(50)
    do {
        $left=$deadline-[DateTimeOffset]::UtcNow
        if ($left.TotalMilliseconds -le 0) { throw 'MCP 响应超时' }
        $line=$Process.StandardOutput.ReadLineAsync().WaitAsync($left).GetAwaiter().GetResult()
        if (!$line) { throw 'MCP 响应缺失' }
        try { $frame=Read-JsonObject $line } catch { throw 'MCP 响应不是可验证的 JSON 对象' }
    } until ($frame.Contains('id'))
    if ($frame['jsonrpc'] -cne '2.0' -or $frame['id'] -isnot [long] -or
        $frame['id'] -ne $Message['id'] -or $frame.Contains('error') -or
        $frame['result'] -isnot [System.Collections.IDictionary]) { throw 'MCP 响应标识或协议状态不符' }
    $frame['result']
}

# 从已解析的工具响应中只取服务端关联 ID；形状合法不表示记录存在，仍须与实际历史比对。
function Get-IsolatedMcpInvocationId($Wire) {
    $meta=$Wire['_meta']; $key='bdtool/invocationId'
    if ($meta -isnot [System.Collections.IDictionary] -or $meta.Count -ne 1 -or $key -cnotin @($meta.Keys) -or
        $meta[$key] -isnot [string] -or $meta[$key] -cnotmatch '\A[0-9a-f]{32}\z') { throw 'MCP 响应关联元数据不符' }
    $meta[$key]
}

# CLI 和 stdio MCP 共用启动、进程收尾和每步绑定断言；业务成功/Partial 由调用方判定。
function Invoke-IsolatedPublicOperation([string]$Source, [string]$Dll, [string]$Operation,
    [string]$Provider, [string]$Project, [string]$RunDirectory, [hashtable]$Query,
    [hashtable]$HostEnvironment, [scriptblock]$AssertTarget) {
    if ($Source -cnotin @('cli','mcp')) { throw '未知入口' }
    $mcp=$Source -ceq 'mcp'
    $dotnet=(Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
    $si=New-IsolatedHostStart $dotnet $Project $RunDirectory $HostEnvironment
    $si.RedirectStandardOutput=$true; $si.RedirectStandardError=$true; $si.RedirectStandardInput=$mcp
    $argsList=if($mcp){@($Dll,'serve')}else{@($Dll,'run',$Operation,'--json','--input-json',($Query|ConvertTo-Json -Depth 12 -Compress))}
    foreach ($v in ($argsList+@('--project',$Project,'--editor-provider',$Provider))) { $si.ArgumentList.Add($v) }
    & $AssertTarget
    $proc=[Diagnostics.Process]::Start($si)
    try {
        $stderr=$proc.StandardError.ReadToEndAsync()
        if ($mcp) {
            $init=Invoke-IsolatedMcpFrame $proc @{id=1;method='initialize';params=@{
                protocolVersion='2025-11-25';capabilities=@{};clientInfo=@{name='p1';version='1'}
            }} $AssertTarget
            if ($init['protocolVersion'] -cne '2025-11-25') { throw 'MCP 协议版本不匹配' }
            Invoke-IsolatedMcpFrame $proc @{method='notifications/initialized';params=@{}} $AssertTarget
            $wire=Invoke-IsolatedMcpFrame $proc @{id=2;method='tools/call';params=@{name=$Operation;arguments=$Query}} $AssertTarget
            # 业务帧已经到达才关闭 stdin，避免 EOF 取消在途请求；继续排空输出，不保留原始正文。
            $proc.StandardInput.Close()
            $trailing=$proc.StandardOutput.ReadToEndAsync()
            if (!$proc.WaitForExit(6500) -or $proc.ExitCode -ne 0) { throw 'MCP 宿主退出失败' }
            $null=$trailing.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult(); $null=$stderr.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
            & $AssertTarget
            return @{ exit=$proc.ExitCode; result=$wire['structuredContent']; wire=$wire }
        }
        $stdout=$proc.StandardOutput.ReadToEndAsync()
        if (!$proc.WaitForExit(65000)) { throw 'CLI 宿主超时' }
        try { $result=Read-JsonObject ($stdout.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()) } catch { throw 'CLI 响应不是可验证的 JSON 对象' }
        $null=$stderr.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
        & $AssertTarget
        return @{ exit=$proc.ExitCode; result=$result }
    } finally {
        if (!$proc.HasExited) { $proc.Kill($true); [void]$proc.WaitForExit(5000) }
        $proc.Dispose()
    }
}

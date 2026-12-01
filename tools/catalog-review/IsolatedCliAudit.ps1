# 不借用业务路由回查，避免验收工具本身制造 Activity；子进程输出只在内存解析。
function Invoke-IsolatedCliAudit([string]$Cli,[string]$Project,[string]$Run,[hashtable]$HostEnv,[scriptblock]$Guard,[string[]]$Arguments,[int]$ExpectedExit=0) {
    $dotnet=(Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
    & $guard
    $si=New-IsolatedHostStart $dotnet $project $run $hostEnv
    $si.RedirectStandardOutput=$true; $si.RedirectStandardError=$true
    foreach ($v in (@($cli,'activity')+$Arguments+@('--project',$project,'--json'))) { $si.ArgumentList.Add($v) }
    $proc=[Diagnostics.Process]::Start($si)
    try {
        $stdout=$proc.StandardOutput.ReadToEndAsync(); $stderr=$proc.StandardError.ReadToEndAsync()
        if (!$proc.WaitForExit(60000) -or $proc.ExitCode -ne $ExpectedExit) { throw "activity $($Arguments[0]) 退出码不符" }
        $null=$stderr.GetAwaiter().GetResult(); Read-JsonObject ($stdout.GetAwaiter().GetResult())
    } finally { if (!$proc.HasExited) { $proc.Kill(); [void]$proc.WaitForExit(5000) }; $proc.Dispose() }
}

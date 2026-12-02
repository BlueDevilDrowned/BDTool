#requires -Version 7.5
<# 仅对本次专用 E 盘测试工程做 B1 验收；PID 必须来自启动该 Editor 的调用方。 #>
param([Parameter(Mandatory)][int]$EditorProcessId)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$area = 'E:/AI/BDTools/M7TestArea/b1-console-run'
$project = [IO.Path]::GetFullPath("$area/UnityProject")
$editor = [IO.Path]::GetFullPath('D:/Unity文件夹/6000.6.0f1/Editor/Unity.exe')
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$cliDir = "$repo/src/BDTool.Cli/bin/Release/net10.0"
$mcpDir = "$repo/src/BDTool.Mcp/bin/Release/net10.0"
$marker = 'B1-' + [guid]::NewGuid().ToString('N')
$env:TMP = $env:TEMP = "$area/tmp"
# 所有关键断言均以非零退出，不能用正常空页掩盖验证失败。
function Require($condition, [string]$reason) { if (!$condition) { throw $reason } }

# 不发现/探测其他工程；先验证本机进程参数、实际监听者和本项目的实时描述符，再发送任何 HTTP。
function Get-BoundInstance {
    $file = Get-Item -LiteralPath "$project/Library/Pipeline/.unity-pipeline-port"
    for ($path = $file.FullName; $path; $path = [IO.Path]::GetDirectoryName($path)) {
        Require (!((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint)) '拒绝经重解析点选择目标'
    }
    $d = Get-Content -Raw -LiteralPath $file.FullName | ConvertFrom-Json -DateKind String
    $proc = Get-CimInstance Win32_Process -Filter "ProcessId=$EditorProcessId"
    $m = [regex]::Matches($proc.CommandLine, '(?i)(?:^|\s)-projectPath\s+(?:"([^"]+)"|(\S+))(?=\s|$)')
    Require ($m.Count -eq 1 -and $proc.ExecutablePath -eq $editor) '不是指定 Unity Editor'
    $arg = $m[0].Groups[1].Value + $m[0].Groups[2].Value
    $age = ([DateTimeOffset]::UtcNow - [DateTimeOffset]::Parse($d.lastHeartbeat)).TotalSeconds
    Require ([IO.Path]::GetFullPath($arg) -eq $project -and [IO.Path]::GetFullPath($d.projectPath) -eq $project -and $d.pid -eq $EditorProcessId -and $age -ge -5 -and $age -lt 60 -and $d.unityVersion -eq '6000.6.0f1' -and $d.evalToken) '实例路径、版本、PID 或心跳不符'
    $listeners = @(Get-NetTCPConnection -LocalPort $d.port -State Listen)
    Require ($listeners.Count -gt 0 -and @($listeners | Where-Object OwningProcess -ne $EditorProcessId).Count -eq 0) '端口不属于目标进程'
    return $d
}

# 只发固定的日志写入/只读查询，令牌、原始正文和堆栈不写入收据。
function Invoke-Pipeline([string]$command, $parameters) {
    $d = Get-BoundInstance
    $body = @{command=$command;parameters=$parameters} | ConvertTo-Json -Depth 5 -Compress
    $r = Invoke-RestMethod -NoProxy -MaximumRedirection 0 -TimeoutSec 15 -Method Post -Uri "http://127.0.0.1:$($d.port)/api/exec" -Headers @{Authorization="Bearer $($d.evalToken)"} -ContentType application/json -Body $body
    Require ($r.success -eq $true) "Official $command 失败"
    return $r.result
}

# 保留相对路径和内容哈希，排除实时缓存、Editor 日志及另行逐条验证的审计文件。
function Get-Inventory {
    foreach ($root in Get-ChildItem -LiteralPath $project -Force | Sort-Object Name) {
        if ($root.Name -in 'Library','Logs','Temp','.bdtool') { continue }
        $files = if ($root.PSIsContainer) { Get-ChildItem -File -Recurse -Force -LiteralPath $root.FullName } else { $root }
        foreach ($f in $files | Sort-Object FullName) { [IO.Path]::GetRelativePath($project,$f.FullName) + ':' + (Get-FileHash -LiteralPath $f.FullName).Hash }
    }
}

# 每批有独立随机标记，以 Official 原始 console get 中的序号、级别作独立对照，不依赖时间猜测。
function Write-Batch($batch) {
    foreach ($level in 'log','warn','error') { $null = Invoke-Pipeline 'console write' @{level=$level;message="$marker/$batch/$level"} }
    $raw = Invoke-Pipeline 'console get' @{tail=80;level='log'}
    $entries = @($raw.entries | Where-Object { $_.message -like "[[]Pipeline] $marker/$batch/*" })
    Require (($entries.level -join ',') -ceq 'log,warn,error') '原始对照缺少测试条目或级别不符'
    return $entries
}

# 比较每个条目的序号、类型、堆栈标志与顺序；分页标志须明确为 false。
function Test-Page($result, $expected) {
    $page = $result.data
    Require ($result.status -ceq 'completed' -and $page.returned -eq $expected.Count -and $page.entries.Count -eq $expected.Count -and $page.reset -eq $false -and $page.dropped -eq $false) '分页状态或条数不符'
    for ($i=0; $i -lt $expected.Count; $i++) {
        $item = $page.entries[$i]; $raw = $expected[$i]
        $keys = ($item.PSObject.Properties.Name | Sort-Object) -join ','
        Require ($keys -ceq 'hasStackTrace,level,logType,message,seeded,sequence,timestampUtc') '公开条目含意外字段或缺少元数据'
        Require ($item.sequence -eq $raw.seq -and $item.level -ceq $raw.level -and $item.logType -ceq $raw.logType -and $item.message -ceq '' -and $item.hasStackTrace -eq (![string]::IsNullOrWhiteSpace($raw.stackTrace)) -and !$item.PSObject.Properties['stackTrace']) '序号、级别或脱敏内容不符'
        Require (($i -eq 0 -or $page.entries[$i-1].sequence -lt $item.sequence) -and $item.sequence -le $page.cursor) '序号不单调或超过游标'
    }
    Require ($page.session -and ($result | ConvertTo-Json -Depth 20) -notmatch $marker) '会话缺失或公开响应泄露标记'
}

# 同一 stdio 会话执行握手与业务调用，按响应 ID 区分通知及结果；超时或异常必须回收宿主。
function Invoke-Follow($arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new('dotnet'); $info.UseShellExecute=$false; $info.CreateNoWindow=$true
    $info.RedirectStandardInput=$true; $info.RedirectStandardOutput=$true; $info.RedirectStandardError=$true
    foreach ($arg in @("$mcpDir/bdtool-mcp.dll",'serve','--project',$project,'--editor-provider','official')) { $info.ArgumentList.Add($arg) }
    $hostProcess = [Diagnostics.Process]::Start($info)
    try {
        $stderr = $hostProcess.StandardError.ReadToEndAsync()
        foreach ($msg in @(@{id=1;method='initialize';params=@{protocolVersion='2025-11-25';capabilities=@{};clientInfo=@{name='b1';version='1'}}},@{method='notifications/initialized';params=@{}},@{id=2;method='tools/call';params=@{name='project.console-get';arguments=$arguments}})) {
            $msg.jsonrpc='2.0'; $hostProcess.StandardInput.WriteLine(($msg | ConvertTo-Json -Compress -Depth 8)); $hostProcess.StandardInput.Flush()
            if (!$msg.id) { continue }
            do {
                $line=$hostProcess.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(20)).GetAwaiter().GetResult()
                Require ($null -ne $line) 'MCP 提前关闭'; $frame=$line | ConvertFrom-Json -DateKind String
                Require ($frame.jsonrpc -ceq '2.0' -and ($null -ne $frame.id -or $frame.method -like 'notifications/*')) 'MCP 帧无效'
            } until ($null -ne $frame.id)
            Require ($frame.id -eq $msg.id -and !$frame.error) 'MCP 请求失败'
            if ($msg.id -eq 1) { Require ($frame.result.protocolVersion -ceq '2025-11-25') 'MCP 握手失败' }
        }
        Require (!$frame.result.isError -and ($frame.result | ConvertTo-Json -Depth 20) -notmatch $marker) 'MCP 业务错误或明文泄露'
        $hostProcess.StandardInput.Close(); Require ($hostProcess.WaitForExit(5000) -and $hostProcess.ExitCode -eq 0) 'MCP 未正常退出'
        return $frame.result.structuredContent
    } finally { if (!$hostProcess.HasExited) { $hostProcess.Kill($true) }; $hostProcess.Dispose() }
}

$null = Get-BoundInstance
$shared = @(Get-ChildItem "$cliDir/BDTool.*.dll" | Where-Object { Test-Path "$mcpDir/$($_.Name)" })
Require ($shared.Count -ge 10 -and $shared.Name -contains 'BDTool.Provider.Official.dll') '缺少共享产品程序集'
foreach ($f in $shared) { Require ((Get-FileHash $f).Hash -eq (Get-FileHash "$mcpDir/$($f.Name)").Hash) '宿主构建不一致' }
$before = @(Get-Inventory)
# 复跑时保留此前的现场；旧审计不仅不能消失，也不能被静默改写。
function Get-AuditFiles {
    $files = @{}
    if (Test-Path "$project/.bdtool") {
        foreach ($f in Get-ChildItem "$project/.bdtool" -Recurse -File -Force) {
            $files[$f.FullName] = (Get-FileHash -LiteralPath $f.FullName).Hash
        }
    }
    return $files
}

$old = Get-AuditFiles
$null = Invoke-Pipeline 'console write' @{level='log';message="$marker/older"}
$a = @(Write-Batch A)
$null = Get-BoundInstance
$first = dotnet "$cliDir/bdtool.dll" run project.console-get --project $project --editor-provider official --json --input-json '{"tail":3,"level":"log"}' | ConvertFrom-Json -DateKind String
Test-Page $first $a
$b = @(Write-Batch B)
$null = Get-BoundInstance
$second = Invoke-Follow @{since=$first.data.cursor;sinceSession=$first.data.session;tail=4;level='warn'}
Test-Page $second @($b[1],$b[2]); Require ($second.data.session -ceq $first.data.session -and $b[0].seq -gt $first.data.cursor) '不是同会话增量'
$after = @(Get-Inventory); Require (!(Compare-Object $before $after)) '项目持久文件清单改变'
$current = Get-AuditFiles
foreach ($key in $old.Keys) { Require ($old[$key] -ceq $current[$key]) '既有审计文件改变' }
$new = @($current.Keys | Where-Object { !$old.ContainsKey($_) }); Require ($new.Count -eq 2) '不是恰好两份新增审计文件'
$sources = @(foreach ($path in $new) {
    $text = Get-Content -Raw -LiteralPath $path; $record = $text | ConvertFrom-Json
    Require ($record.operationId -ceq 'project.console-get' -and $record.providerId -ceq 'official' -and $record.status -ceq 'completed' -and $record.exitCode -eq 0 -and !$record.changedAssets.Count -and $text -notmatch $marker) '审计来源以外的字段或脱敏不符'
    Require (!$text.Contains($first.data.session) -and $record.input.previewJson -notmatch '"since"' -and $record.output.previewJson -notmatch '"cursor"') 'Activity 持久化了内存会话或游标'
    Require ($record.traceId -ceq $record.activityId -and ([IO.Path]::GetFileNameWithoutExtension($path)) -ceq $record.activityId) 'Activity 身份不符'
    $expected = if ($record.source -ceq 'cli') { $first } else { $second }
    $preview = $record.output.previewJson | ConvertFrom-Json -DateKind String
    foreach ($item in $preview.data.entries) { Require ($item.message.'$redacted' -eq $true -and !$item.PSObject.Properties['stackTrace']) 'Activity 出现未脱敏条目' }
    Require (($preview.data.entries.sequence -join ',') -ceq ($expected.data.entries.sequence -join ',')) 'Activity 与对应调用序号不符'
    $record.source
})
Require ((($sources | Sort-Object) -join ',') -ceq 'cli,mcp') 'Activity 来源不符'
# 仅返回可公开的证明摘要，清单摘要的输入是按序的相对路径、冒号与 SHA-256（LF 分隔）。
function Get-TextHash([string]$text) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text))).ToLowerInvariant()
}
[ordered]@{
    inventoryBeforeSha256 = Get-TextHash ($before -join "`n")
    inventoryAfterSha256 = Get-TextHash ($after -join "`n")
    cliSequences = @($first.data.entries.sequence)
    mcpSequences = @($second.data.entries.sequence)
    cliLevels = @($first.data.entries.level)
    mcpLevels = @($second.data.entries.level)
    comparedEntriesWithStack = @(@($a + $b[1] + $b[2]) | Where-Object { $_.stackTrace }).Count
    sharedAssemblies = $shared.Count
    sameSession = $true
    followAdvanced = $true
    persistedFilesCompared = $before.Count
    activitySources = @($sources | Sort-Object)
    provider = 'official'
} | ConvertTo-Json

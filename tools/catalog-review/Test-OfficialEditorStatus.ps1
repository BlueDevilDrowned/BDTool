#requires -Version 7.5
<# 只对事先启动的 B2 隔离 Editor 验收；每次访问前重新验证同一实例，不进行全局发现。 #>
param([Parameter(Mandatory)][int]$EditorProcessId, [ValidatePattern('\A[a-f0-9]{32}\z')][string]$SampleRun)
$ErrorActionPreference = 'Stop'
$area = 'E:/AI/BDTools/M7TestArea/b2-editor-run'
if($SampleRun){$area="E:/AI/BDTools/M7TestArea/p1-console-sample/$SampleRun"}
$project = [IO.Path]::GetFullPath("$area/UnityProject")
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$cli = "$repo/src/BDTool.Cli/bin/Release/net10.0/bdtool.dll"
$env:TEMP = $env:TMP = "$area/tmp"
$env:DOTNET_CLI_HOME = "$area/home"
$events = "$project/Temp/b2-events"
$subject = "$project/Assets/B2Subject.cs"
function Assert-Fact($value, [string]$reason) { if (!$value) { throw $reason } }

# 比较本次启动参数、工程描述符、新鲜心跳和端口所有者；不读取或探测其他项目。
function Get-Binding {
    $file="$project/Library/Pipeline/.unity-pipeline-port"
    # 域重载时先出现占位文件，再发布带心跳的描述符。在本工程本地等待，不发 HTTP、不扫描其他端口。
    $deadline=[datetime]::UtcNow.AddSeconds(20)
    do {
        for ($path=$file; $path; $path=[IO.Path]::GetDirectoryName($path)) {
            $item=Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
            if($item){Assert-Fact (!($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) '工程路径含重解析点'}
        }
        try {$d=Get-Content -Raw -LiteralPath $file -ErrorAction Stop | ConvertFrom-Json -DateKind String -AsHashtable -ErrorAction Stop} catch {$d=$null}
        if($d -is [System.Collections.IDictionary] -and $d['lastHeartbeat']){break}
        Assert-Fact ([datetime]::UtcNow -lt $deadline) '本工程未发布带心跳的实例描述符'
        Start-Sleep -Milliseconds 250
    } while($true)
    $proc = Get-CimInstance Win32_Process -Filter "ProcessId=$EditorProcessId"
    $m = [regex]::Matches($proc.CommandLine, '(?i)(?:^|\s)-projectPath\s+(?:"([^"]+)"|(\S+))(?=\s|$)')
    Assert-Fact ($m.Count -eq 1 -and $proc.ExecutablePath -eq [IO.Path]::GetFullPath('D:/Unity文件夹/6000.6.0f1/Editor/Unity.exe')) '不是本次启动的指定 Editor'
    $age = ([DateTimeOffset]::UtcNow - [DateTimeOffset]::Parse($d.lastHeartbeat)).TotalSeconds
    Assert-Fact ([IO.Path]::GetFullPath($m[0].Groups[1].Value+$m[0].Groups[2].Value) -eq $project -and [IO.Path]::GetFullPath($d.projectPath) -eq $project -and $d.pid -eq $EditorProcessId -and $age -ge -5 -and $age -lt 60 -and $d.unityVersion -eq '6000.6.0f1' -and $d.evalToken) '实例绑定或心跳不符'
    $listeners = @(Get-NetTCPConnection -LocalPort $d.port -State Listen)
    Assert-Fact ($listeners.Count -gt 0 -and @($listeners | Where-Object OwningProcess -ne $EditorProcessId).Count -eq 0) '不是隔离 Editor 的监听端口'
    $d
}

# 上游只读采样；不对外输出路径、令牌或正文。
function Get-Upstream {
    $d = Get-Binding
    $r = Invoke-RestMethod -NoProxy -MaximumRedirection 0 -TimeoutSec 5 -Method Post -Uri "http://127.0.0.1:$($d.port)/api/exec" -Headers @{Authorization="Bearer $($d.evalToken)"} -ContentType application/json -Body '{"command":"console status","parameters":{}}'
    Assert-Fact ($r.success -eq $true) '未读到 Official Console 状态'
    $r.result
}

# 只摘取公开状态、缓冲计数和首个错误码，不把 doctor 明细、Activity 身份或原始输出写入收据。
function Read-Public([string]$op,[string]$target=$project) {
    if ($target -eq $project) { $null=Get-Binding } else {
        Assert-Fact ($target -eq "$area/OfflineProject" -and !(Test-Path "$target/Library")) '离线对照不应有描述符'
    }
    $auditRoot="$target/.bdtool/state/activity"
    $prior=@(if (Test-Path $auditRoot) { (Get-ChildItem $auditRoot -File -Recurse -Filter '*.json').FullName })
    $begin = [DateTimeOffset]::UtcNow
    $raw = dotnet $cli run $op --project $target --editor-provider official --json
    $exit = $LASTEXITCODE
    $end = [DateTimeOffset]::UtcNow
    $r = ($raw -join "`n") | ConvertFrom-Json -DateKind String
    $s = [ordered]@{op=$op;begin=$begin.ToString('O');end=$end.ToString('O');exit=$exit;status=$r.status}
    $new=@(Get-ChildItem $auditRoot -File -Recurse -Filter '*.json' | Where-Object { $_.FullName -notin $prior })
    Assert-Fact ($new.Count -eq 1) '不是唯一新增 Activity'
    $record=Get-Content -Raw -LiteralPath $new[0].FullName | ConvertFrom-Json
    $provider=if ($op -ceq 'project.console-status') { 'official' } else { 'local' }
    Assert-Fact ($record.source -ceq 'cli' -and $record.operationId -ceq $op -and $record.providerId -ceq $provider -and $record.status -ceq $r.status -and $record.exitCode -eq $exit -and !$record.changedAssets.Count) 'Activity 与本次调用不一致'
    $s.auditProvider=$record.providerId
    if ($r.errors.Count) { $s.code=$r.errors[0].code }
    switch ($op) {
        'project.context' { $s.connected=$r.data.editor.connected; $s.state=$r.data.editor.status; $s.provider=$r.data.editor.providerId }
        'system.doctor' { $s.connected=$r.data.unity.connected; $s.state=$r.data.unity.integration; $s.check=($r.data.checks|Where-Object id -eq 'unity.connection').status }
        'project.console-status' { if ($exit -eq 0) { $s.summary=$r.data } }
    }
    [pscustomobject]$s
}

# 固定夹具原文才允许注入；使用同目录原子改名，避免 Editor 看到半写入的指令。
function Send-FixtureRequest([string]$action) {
    $null=Get-Binding
    $flag="$project/Temp/b2-request"
    $tmp="$flag.$([guid]::NewGuid().ToString('N'))"
    [IO.File]::WriteAllText($tmp,$action); [IO.File]::Move($tmp,$flag)
}

# 等待本轮新事件；不能把上一次编译、或尚未刷新的失败位当作本轮的结果。
function Wait-State([int]$skip,[string]$event,[bool]$failed) {
    $deadline=[DateTimeOffset]::UtcNow.AddSeconds(90)
    do {
        $lines=@(Get-Content -LiteralPath $events | Select-Object -Skip $skip)
        if (($lines -match " $event$") -and ($lines -match ' end$')) {
            # 重载期间描述符可以消失；只能等待本工程重新发布，绝不回退到其他实例。
            if (!(Test-Path -LiteralPath "$project/Library/Pipeline/.unity-pipeline-port")) { Start-Sleep -Milliseconds 300; continue }
            $sample=Get-Upstream
            if ($sample.groundTruth.compiling -is [bool] -and !$sample.groundTruth.compiling -and $sample.groundTruth.compilationFailed -is [bool] -and $sample.groundTruth.compilationFailed -eq $failed) { return $sample }
        }
        Start-Sleep -Milliseconds 300
    } while ([DateTimeOffset]::UtcNow -lt $deadline)
    throw "未看到本轮 $event 的稳定采样"
}

# 同一稳定窗口读三个入口，并对照读取前后的真实缓冲区计数、编译采样。
function Read-Stable([bool]$failed) {
    $a=Get-Upstream
    $calls=@(foreach ($op in 'project.context','system.doctor','project.console-status') { Read-Public $op })
    $b=Get-Upstream
    foreach ($r in $calls) { Assert-Fact ($r.exit -eq 0 -and $r.status -eq 'completed') "稳定窗口 $($r.op) 未完成" }
    Assert-Fact ($calls[0].provider -ceq 'official' -and $calls[0].state -ceq 'ready' -and $calls[0].connected -eq $true -and $calls[1].state -ceq 'ready' -and $calls[1].connected -eq $true -and $calls[1].check -ceq 'pass') '连接状态不符'
    foreach ($s in $a,$b) {
        Assert-Fact ($s.groundTruth.compiling -is [bool] -and !$s.groundTruth.compiling -and $s.groundTruth.compilationFailed -is [bool] -and $s.groundTruth.compilationFailed -eq $failed) '不是稳定编译采样'
        Assert-Fact ($calls[2].summary.errors -eq $s.counts.error -and $calls[2].summary.warnings -eq $s.counts.warn -and $calls[2].summary.logs -eq $s.counts.log) '读取窗口内计数未对齐'
    }
    Assert-Fact ($calls[2].summary.compilationFailed -is [bool] -and $calls[2].summary.compilationFailed -eq $failed) '公共失败位不符'
    if($SampleRun){
        Assert-Fact ($calls[2].summary.compiling -is [bool] -and !$calls[2].summary.compiling -and $calls[2].summary.sampleAgeMs -is [long] -and $calls[2].summary.sampleAgeMs -ge 0) '稳定窗口缺少真实编译样本或年龄'
    }
    $calls
}

$null=Get-Binding
Assert-Fact ([IO.File]::ReadAllText($subject) -ceq "internal class B2Subject {}`n" -and (Get-Content $events -Tail 1) -match ' loaded$') '夹具并非初始状态'
$before=(Get-FileHash $subject).Hash
$ok=Read-Stable $false
$skip=@(Get-Content $events).Count
try {
    $hold="$project/Temp/b2-hold"
    $null=Get-Binding
    $stream=[IO.File]::Open($hold,'CreateNew','Write','None'); $stream.Dispose()
    try {
        Send-FixtureRequest fail
        $until=[datetime]::UtcNow.AddSeconds(15)
        while (!(@(Get-Content $events | Select-Object -Skip $skip) -match ' begin:True$')) {
            Assert-Fact ([datetime]::UtcNow -lt $until) '未捕捉到真实编译事件'
            Start-Sleep -Milliseconds 100
        }
        if($SampleRun){$sampleBefore=(Get-Upstream).groundTruth}
        $transition=@(foreach ($op in 'project.context','system.doctor','project.console-status') { Read-Public $op })
        Assert-Fact (@($transition | Where-Object { $_.status -cne 'completed' -or $_.exit -ne 0 }).Count -eq 0 -and $transition[0].state -ceq 'ready' -and $transition[1].check -ceq 'pass' -and $transition[2].summary.compilationFailed -is [bool] -and !$transition[2].summary.compilationFailed) '编译回调窗口的公开观察改变；请复核含义'
        if($SampleRun){
            $sampleAfter=(Get-Upstream).groundTruth; $summary=$transition[2].summary
            Assert-Fact ($sampleBefore.sampledUtc -ceq $sampleAfter.sampledUtc -and $summary.compiling -is [bool] -and $summary.compiling -eq $sampleBefore.compiling -and $summary.sampleAgeMs -is [long] -and $summary.sampleAgeMs -ge $sampleBefore.ageMs -and $summary.sampleAgeMs -le $sampleAfter.ageMs -and $sampleAfter.ageMs -gt $sampleBefore.ageMs) '主线程保留窗口的样本或上游年龄不符'
        }
        Assert-Fact (!(@(Get-Content $events | Select-Object -Skip $skip) -match ' end$')) '读取跨越编译窗口'
    } finally { Remove-Item -LiteralPath $hold }
    $null=Wait-State $skip 'expected-compiler-error' $true
    $broken=Read-Stable $true
} finally {
    if ([IO.File]::ReadAllText($subject) -ceq "#error B2_EXPECTED_FAILURE`n") {
        $fixSkip=@(Get-Content $events).Count
        Send-FixtureRequest fix
        $null=Wait-State $fixSkip 'loaded' $false
    }
}
Assert-Fact ((Get-FileHash $subject).Hash -ceq $before) '未恢复夹具源文件'
$fixed=Read-Stable $false
$offline="$area/OfflineProject"
$null=New-Item -ItemType Directory -Force "$offline/ProjectSettings"
Copy-Item "$project/ProjectSettings/ProjectVersion.txt" "$offline/ProjectSettings/ProjectVersion.txt"
$missing=@(foreach ($op in 'project.context','system.doctor','project.console-status') { Read-Public $op $offline })
Assert-Fact ($missing[0].status -ceq 'completed' -and $missing[0].state -ceq 'not-found' -and !$missing[0].connected -and $missing[1].check -ceq 'warn' -and !$missing[1].connected -and $missing[2].code -ceq 'EDITOR_NOT_FOUND' -and $missing[2].exit -ne 0) '无描述符对照不符'
[ordered]@{baseline=$ok;transition=$transition;failed=$broken;recovered=$fixed;offline=$missing;compilerEvents=@(Get-Content $events|Select-Object -Skip $skip);subjectRestored=$true} | ConvertTo-Json -Depth 6

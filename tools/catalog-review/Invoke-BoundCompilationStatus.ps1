. "$PSScriptRoot/OfficialDirectStatusSample.ps1"

# 只在实例身份断言通过后从同一 E 工程读取认证；不接受调用方指定的 URL 或凭据路径。
function Get-DirectStatusCredential([string]$Project,[int]$Port,[int]$EditorId,[scriptblock]$AssertBinding) {
    & $AssertBinding
    $descriptor="$Project/Library/Pipeline/.unity-pipeline-port"
    Assert-IsolatedProbePath $descriptor -File
    try {
        $d=Read-JsonObject ([IO.File]::ReadAllText($descriptor))
        if ($d['pid'] -isnot [long] -or $d['pid'] -ne $EditorId -or $d['port'] -isnot [long] -or $d['port'] -ne $Port -or
            $d['projectPath'].Replace('/','\') -ine $Project.Replace('/','\') -or $d['unityVersion'] -cne '6000.6.0f1' -or
            $d['evalToken'] -isnot [string] -or $d['evalToken'] -cnotmatch '\A[A-Za-z0-9._~+/=-]{1,4096}\z') { throw 'mismatch' }
        ConvertTo-SecureString -String $d['evalToken'] -AsPlainText -Force
    } catch { throw '未能从已绑定的同一实例验证直接路由凭据' }
}

# 验证同一轮事件的完整前缀。时间倒序、域重载后换 ID、额外或不完整的行均不能证明命中。
function ConvertFrom-DirectCompilationEvents([string]$Text) {
    $state=@{count=0;round='';text=$Text}
    if (!$Text) { return $state }
    $lines=$Text.Split("`n")
    if ($lines[-1] -cne '' -or $lines.Length -gt 4) { throw '编译见证不是完整的有界前缀' }
    $order=@('requested','begin','end'); $previous=[datetimeoffset]::MinValue
    for ($i=0; $i -lt $lines.Length-1; $i++) {
        if ($lines[$i] -cnotmatch '\A(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{7}Z)\t([a-f0-9]{32})\t(requested|begin|end)\z') { throw '无效编译见证行' }
        $date=[datetimeoffset]::ParseExact($Matches[1],"yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",[cultureinfo]::InvariantCulture,[Globalization.DateTimeStyles]::AssumeUniversal)
        if ($Matches[3] -cne $order[$i] -or $date -lt $previous -or ($i -and $Matches[2] -cne $state.round)) { throw '编译轮次、顺序或时间不一致' }
        $state.round=$Matches[2]; $state.count++; $previous=$date
    }
    $state
}

# 写端持有同一新建句柄；短时共享读取，不反向锁住 Unity 的事件回调。
function Read-DirectCompilationEvents([string]$File) {
    if (!(Test-IsolatedDiagnosisEvidenceFile $File)) { return ConvertFrom-DirectCompilationEvents '' }
    $stream=[IO.File]::Open($File,'Open','Read','ReadWrite')
    try {
        if ($stream.Length -gt 512) { throw '编译见证超出固定格式上限' }
        $bytes=[byte[]]::new($stream.Length); $stream.ReadExactly($bytes,0,$bytes.Length)
        ConvertFrom-DirectCompilationEvents ([Text.Encoding]::ASCII.GetString($bytes))
    } finally { $stream.Dispose() }
}

# 只有接收后仍处于同一打开窗口且后来补齐 end 的样本才被认可；客户端时间戳不是 Editor 证明。
function Test-DirectCompilationWindow($Before,$Sample,$After,$Final) {
    $Before.count -eq 2 -and $Before.text -ceq $After.text -and $After.count -eq 2 -and
        $Final.count -eq 3 -and $Final.text.StartsWith($Before.text,[StringComparison]::Ordinal) -and
        $Sample.kind -ceq 'status' -and $Sample.httpStatus -eq 200 -and $Sample.compiling -is [bool] -and $Sample.compiling
}

# 基线 + 最多一次窗口 GET。唯一 PID、描述符和监听复核失败即停止；绝不跨实例重试或补发编译请求。
function Invoke-BoundCompilationStatus([string]$Project,[int]$Port,[int]$EditorId,[scriptblock]$AssertBinding) {
    $temp="$Project/Temp"; Assert-IsolatedProbePath $temp
    $events="$temp/p1-direct-events"; $request="$temp/p1-direct-request"; $staged="$temp/p1-direct-request.pending"
    foreach ($f in $events,$request,$staged) { if (Test-IsolatedDiagnosisEvidenceFile $f) { throw '直接采样必须使用从未投递的本轮工程' } }
    $token=Get-DirectStatusCredential $Project $Port $EditorId $AssertBinding
    try {
        $baseline=Invoke-OfficialDirectStatusSample -Port $Port -AssertBinding $AssertBinding -DeadlineMs 5000 -BearerToken $token
        if ($baseline.kind -cne 'status' -or $baseline.compiling -isnot [bool] -or $baseline.compiling) { throw "未取得有效空闲基线，未请求编译（分类=$($baseline.kind)）" }
        # 输入在本工程 Temp 内以不覆盖的原子重命名发布，不留下半写请求。
        $stream=[IO.File]::Open($staged,'CreateNew','Write','None')
        try { $bytes=[Text.Encoding]::ASCII.GetBytes("compile`n"); $stream.Write($bytes,0,$bytes.Length) } finally { $stream.Dispose() }
        & $AssertBinding
        Assert-IsolatedProbePath $staged -File; [IO.File]::Move($staged,$request,$false)
        $clock=[Diagnostics.Stopwatch]::StartNew(); $before=$null; $after=$null; $sample=$null; $last=''
        do {
            $state=Read-DirectCompilationEvents $events
            if (!$state.text.StartsWith($last,[StringComparison]::Ordinal)) { throw '编译见证前缀发生变化' }
            $last=$state.text
            if ($state.count -eq 2 -and $null -eq $sample) {
                $before=$state
                $sample=Invoke-OfficialDirectStatusSample -Port $Port -AssertBinding $AssertBinding -DeadlineMs 5000 -BearerToken $token
                if ($sample.kind -ceq 'binding_error') { throw '窗口绑定失效，不采信样本或补发请求' }
                $after=Read-DirectCompilationEvents $events
                if (!$after.text.StartsWith($last,[StringComparison]::Ordinal)) { throw '窗口响应后见证前缀发生变化' }; $last=$after.text
            }
            if ($state.count -eq 3) { break }
            Start-Sleep -Milliseconds 25
        } while ($clock.Elapsed.TotalSeconds -lt 90)
        & $AssertBinding
        $hit=$null -ne $sample -and (Test-DirectCompilationWindow $before $sample $after $state)
        [ordered]@{baseline=$baseline;window=$sample;eventsObserved=$state.count;compilingWitnessed=$hit}
    } finally { $token.Dispose() }
}

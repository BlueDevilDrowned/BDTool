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

# 仅读 PID；其他工程的命令行既不解释也不转成文件访问。
function Get-DiagnosisUnityProcesses {
    try { Get-CimInstance -ClassName Win32_Process -Filter "Name='Unity.exe'" -Property ProcessId -ErrorAction Stop }
    catch { throw '无法枚举 Unity 进程，拒绝验收' }
}

# 离线/启动前必须无 Unity；任何在线操作之前仍必须只见本轮 PID。
function Assert-NoUnexpectedUnity([int]$EditorId = 0) {
    $processes = @(Get-DiagnosisUnityProcesses)
    if ($EditorId -eq 0) {
        if ($processes.Count -ne 0) { throw '离线或启动前还存在 Unity 实例，拒绝验收' }
    } elseif ($processes.Count -ne 1 -or $processes[0].ProcessId -ne $EditorId) {
        throw '未证明唯一已知 Unity 实例（含其他 worker），拒绝验收'
    }
}

# 仅为诊断启动器刚建好的工程预置设置；禁止碰已导入、有用户设置或正在运行的工程。
function Initialize-IsolatedDiagnosisUserSettings([string]$Project) {
    if ($Project.Replace('/','\') -notmatch '\AE:\\AI\\BDTools\\M7TestArea\\(?:p1-console-sample|p1-akio-dependency)\\[0-9a-f]{32}\\UnityProject\z') {
        throw '只接受本轮诊断启动器的新隔离工程'
    }
    Assert-NoUnexpectedUnity
    Assert-IsolatedProbePath $Project
    if (@([IO.DirectoryInfo]::new($Project).EnumerateFileSystemInfos() |
            Where-Object { $_.Name -in @('Library','Temp','UserSettings') }).Count) {
        throw '诊断工程已有导入或用户设置痕迹，不写入诊断预设'
    }
    $settings="$Project/UserSettings"
    [void][IO.Directory]::CreateDirectory($settings)
    Assert-IsolatedProbePath $settings
    # 只声明本次验收需要的导入设置，不从其他工程复制用户配置。
    $editorUserSettings=@"
%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!162 &1
EditorUserSettings:
  m_ObjectHideFlags: 0
  serializedVersion: 5
  m_DesiredImportWorkerCount: 1
  m_StandbyImportWorkerCount: 0
  m_IdleImportWorkerShutdownDelay: 1000
"@
    $initialFiles=[ordered]@{
        'Search.settings' = "indexOnEditorStartup = false`n"
        'EditorUserSettings.asset' = $editorUserSettings + "`n"
    }
    foreach ($entry in $initialFiles.GetEnumerator()) {
        $content=[Text.Encoding]::UTF8.GetBytes($entry.Value)
        # CreateNew 不覆盖已有文件，即使路径在前置检查后才出现。
        $stream=[IO.File]::Open("$settings/$($entry.Key)",[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try { $stream.Write($content,0,$content.Length) }
        finally { $stream.Dispose() }
    }
}

# 证据文件可以尚未生成，但路径越界、重解析点等不是可重试的未就绪状态。
function Test-IsolatedDiagnosisEvidenceFile([string]$Path) {
    try { Assert-IsolatedProbePath $Path -File; $true }
    catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] { $false }
}

# 仅供启动等待：额外 Unity 先自然退出，不推断它们是 worker，也不触碰它们。
# InspectEvidence 只能读取本轮 E 盘证据与本地绑定元数据，不能发任何 CLI/MCP/HTTP 请求。
function Wait-IsolatedDiagnosisStartup($Process, [string]$Project, [string]$RunDirectory,
                                      [string]$Provider, [string]$RunId, [scriptblock]$InspectEvidence) {
    $clock=[Diagnostics.Stopwatch]::StartNew()
    do {
        if ($Process.HasExited) { throw "$Provider 本轮 Unity 启动期退出（exit=$($Process.ExitCode)）；未调用诊断。run=$RunId" }
        Assert-IsolatedProbePath $RunDirectory
        Assert-IsolatedProbePath $Project
        $processes=@(Get-DiagnosisUnityProcesses)
        if ($processes.Count -eq 0 -or $Process.Id -notin $processes.ProcessId) {
            $pending="未在进程快照中见到本轮 PID=$($Process.Id)（Unity.exe 数量=$($processes.Count)）"
        } elseif ($processes.Count -ne 1) {
            $pending="仍有 $($processes.Count - 1) 个额外 Unity.exe，未达到唯一启动 PID=$($Process.Id)"
        } else {
            $check=& $InspectEvidence
            if ($null -ne $check.evidence) { return $check.evidence }
            $pending=$check.pending
        }
        if ($clock.Elapsed.TotalSeconds -ge 240) {
            throw "$Provider 隔离启动等待超时（240 秒）：$pending；未调用诊断。run=$RunId"
        }
        Start-Sleep -Milliseconds 500
    } while ($true)
}

# Official 只读取目标工程的描述符，固定 PID/创建时间/端口；不追随任何描述符里的工程路径。
function Get-VerifiedOfficialBinding([string]$Project, [int]$EditorId, [string]$EditorExecutable) {
    Assert-NoUnexpectedUnity $EditorId
    $file = "$Project/Library/Pipeline/.unity-pipeline-port"
    Assert-IsolatedProbePath $file -File
    try {
        $d = Read-JsonObject ([IO.File]::ReadAllText($file))
        $age = ([DateTimeOffset]::UtcNow - [DateTimeOffset]::Parse([string]$d['lastHeartbeat'])).TotalSeconds
        if ($d['projectPath'] -isnot [string] -or $d['projectPath'].Replace('/','\') -ine $Project.Replace('/','\') -or
            $d['pid'] -isnot [long] -or $d['pid'] -ne $EditorId -or $d['port'] -isnot [long] -or
            ($d['port'] -lt 1 -or $d['port'] -gt 65535) -or $d['unityVersion'] -cne '6000.6.0f1' -or
            $d['evalToken'] -isnot [string] -or [string]::IsNullOrWhiteSpace($d['evalToken']) -or
            $age -lt -5 -or $age -ge 60) { throw 'descriptor' }
    } catch { throw 'Official 工程描述符的路径、版本、PID、端口、凭据或心跳未获证明' }
    $proc = Get-CimInstance -ClassName Win32_Process -Filter "ProcessId=$EditorId" -Property ProcessId, Name, ExecutablePath, CommandLine, CreationDate
    if ($proc.Name -ine 'Unity.exe' -or $proc.ExecutablePath -ine $EditorExecutable -or $proc.CreationDate -isnot [datetime]) {
        throw 'Official PID 不是启动器指定的 Editor'
    }
    Assert-EditorProject @(Read-EditorArguments $proc.CommandLine) $proc.ExecutablePath $Project.Replace('/','\')
    $listeners = @(Get-NetTCPConnection -State Listen -LocalPort $d['port'])
    if (@($listeners | Where-Object LocalAddress -CEQ '127.0.0.1').Count -ne 1 -or
        @($listeners | Where-Object { $_.OwningProcess -ne $EditorId -or $_.LocalAddress -cnotin @('127.0.0.1','::1') }).Count) {
        throw 'Official 端口不是目标 PID 的独占回环监听'
    }
    '{0}|{1}|{2}' -f $EditorId,$proc.CreationDate.ToUniversalTime().Ticks,$d['port']
}

# 由启动器持有的 Process 对象证明本轮进程未退出；CIM 提供同一 PID 的可执行文件和项目参数。
function Assert-OwnedDiagnosisEditor($Process, [string]$Project, [string]$EditorExecutable) {
    if ($Process.HasExited) { throw '本轮 Unity 已退出，未能证明在线绑定' }
    Assert-NoUnexpectedUnity $Process.Id
    Assert-IsolatedProbePath $Project
    $info=Get-CimInstance -ClassName Win32_Process -Filter "ProcessId=$($Process.Id)" -Property ProcessId, Name, ExecutablePath, CommandLine, CreationDate
    if ($info.Name -ine 'Unity.exe' -or $info.ExecutablePath -ine $EditorExecutable -or $info.CreationDate -isnot [datetime] -or
        [Math]::Abs(($info.CreationDate.ToUniversalTime()-$Process.StartTime.ToUniversalTime()).TotalSeconds) -gt 1) {
        throw 'Unity 进程不再对应本轮启动记录'
    }
    Assert-EditorProject @(Read-EditorArguments $info.CommandLine) $info.ExecutablePath $Project.Replace('/','\')
}

# 只有核实仍是自有 E 工程才发送夹具退出通知；门禁失败时仅终止所持子进程，不接触外部实例。
function Stop-OwnedDiagnosisEditor($Process, [string]$Project, [string]$EditorExecutable, [string]$RunDirectory, [bool]$Ready) {
    try {
        if (!$Process.HasExited -and $Ready) {
            Assert-OwnedDiagnosisEditor $Process $Project $EditorExecutable
            Assert-IsolatedProbePath $RunDirectory
            $signal=[IO.File]::Open("$RunDirectory/end-test",[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
            $signal.Dispose()
            if (!$Process.WaitForExit(20000)) { throw '本轮 Unity 未正常退出' }
        }
        if ($Ready -and $Process.ExitCode -ne 0) { throw "本轮 Unity 退出码为 $($Process.ExitCode)" }
    } finally {
        # Process 对象来自本轮 Start；进程树中的后代并不自动继承该工程的身份证明。
        try {
            if (!$Process.HasExited) {
                $Process.Kill()
                if (!$Process.WaitForExit(10000)) { throw '所持 Editor 主进程未退出，不得启动下一组' }
            }
        } finally { $Process.Dispose() }
    }
}

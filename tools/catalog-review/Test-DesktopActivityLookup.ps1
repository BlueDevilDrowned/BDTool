#requires -Version 7.5
<#
.SYNOPSIS
    在同一真实窗口核对成功、失败 Activity 的五字段和附件声明，并验证未找到状态；不打开 Unity。
.DESCRIPTION
    先在此工作树构建同一份 Release CLI、MCP、Desktop（.NET 10 Windows Desktop）。
    从已登录且未锁屏的 Windows 桌面执行 pwsh -NoProfile -File <此脚本>；不会使用离屏/模型替代。
    仅创建 E 盘测试区的一次性合成目录，不复制已有工程。输出指纹及结论，不输出业务关联号或原始响应。
.PARAMETER ExternalOutput
    使成功调用生成外置审计输出，比较历史引用与文件全量字节，并在 MCP/Desktop 比较同号输出声明的六个字段。
#>
[CmdletBinding()]
param([string]$DotnetRoot = 'C:\Program Files\dotnet', [switch]$ExternalOutput)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/IsolatedEditorDiagnosisChecks.ps1"
. "$PSScriptRoot/SessionActivityWire.ps1"
. "$PSScriptRoot/DesktopActivityExternalOutput.ps1"

# 验收只公开脚本定义的标签。意外的 IO／JSON／系统异常可能包含路径或业务值，不打印原话。
trap {
    $label = $_.Exception.Data['DesktopLookupCheck']
    if ($label -isnot [string]) { $label = "未公开的执行错误（脚本行 $($_.InvocationInfo.ScriptLineNumber)）" }
    [Console]::Error.WriteLine("Desktop Activity 验收失败：$label")
    exit 1
}

# SessionActivityWire 的回调；标签由脚本定义，不传入应用响应或私有路径。
function Confirm-Session([bool]$Ok, [string]$Label) {
    if (!$Ok) {
        $failure = [InvalidOperationException]::new()
        $failure.Data['DesktopLookupCheck'] = $Label
        throw $failure
    }
}

# 除 E 盘隔离区外，只接受 C 盘的系统组件；在打开文件前逐级检查，不经过链接。
function Assert-DesktopSystemPath([string]$Path, [switch]$File) {
    $full = [IO.Path]::GetFullPath($Path)
    Confirm-Session ($full -ieq $Path.Replace('/', '\') -and $full.StartsWith('C:\', [StringComparison]::OrdinalIgnoreCase)) '系统组件路径不在 C 盘'
    $current = 'C:\'
    $parts = $full.Substring(3).Split('\')
    for ($index = -1; $index -lt $parts.Count; $index++) {
        if ($index -ge 0) { $current = [IO.Path]::Combine($current, $parts[$index]) }
        $attr = [IO.File]::GetAttributes($current)
        $directory = [bool]($attr -band [IO.FileAttributes]::Directory)
        Confirm-Session (!(($attr -band [IO.FileAttributes]::ReparsePoint)) -and
            $directory -eq !($File -and $index -eq $parts.Count - 1)) '系统组件路径含链接或类型不符'
    }
}

# 复用 CLI/MCP 的 Release 布局、catalog 与哈希校验，再要求 Desktop 加载相同共享程序集。
function Get-DesktopLookupBuild {
    $pair = Get-DiagnosisBuild
    $desktop = [IO.Path]::GetFullPath("$PSScriptRoot/../../src/BDTool.Desktop/bin/Release/net10.0-windows")
    Assert-IsolatedProbePath $desktop
    Assert-PlainPackage $desktop # 加载目录、设计资源及其子项也不能将读操作带到其他卷。
    $cliDirectory = [IO.Path]::GetDirectoryName($pair.cli)
    $shared = @(Get-ChildItem -LiteralPath $cliDirectory -Filter 'BDTool.*.dll' -File | ForEach-Object Name | Sort-Object -CaseSensitive)
    $rows = @(foreach ($name in $shared + @('catalog/operations.json')) {
        $source = Join-Path $cliDirectory $name; $target = Join-Path $desktop $name
        Assert-IsolatedProbePath $target -File
        $hash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
        Confirm-Session ($hash -ceq (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash) 'Desktop 与 CLI/MCP 的公共程序集或目录不同构建'
        "$name|$hash"
    })
    foreach ($name in 'BDTool.Desktop.exe','BDTool.Desktop.dll','BDTool.Desktop.deps.json','BDTool.Desktop.runtimeconfig.json','BDTool.Presentation.dll') {
        $target = Join-Path $desktop $name
        Assert-IsolatedProbePath $target -File
        $rows += "$name|$((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash)"
    }
    $pair.desktop = Join-Path $desktop 'BDTool.Desktop.exe'
    $pair.desktopSha256 = Get-DiagnosisDigest $rows
    $pair
}

# 所有宿主启动与 MCP 发帧前均验证显式绑定、无 Editor/描述符，以及项目、HOME/TEMP 都在 E 盘。
function Assert-SessionTarget([string]$Project) {
    Confirm-Session ($Project -ceq $fixtureProject) '拒绝非本轮生成的工程'
    foreach ($directory in $run,$Project,(Join-Path $Project 'Assets'),$privateHome,$tempDir) { Assert-IsolatedProbePath $directory }
    Confirm-Session (!(Test-Path -LiteralPath $noEditor)) '隔离用 Akio 可执行文件已经存在'
    foreach ($entry in [IO.DirectoryInfo]::new($Project).EnumerateFileSystemInfos()) {
        Confirm-Session ($entry -is [IO.DirectoryInfo] -and $entry.Name -cin @('Assets','.bdtool') -and
            !(($entry.Attributes -band [IO.FileAttributes]::ReparsePoint))) '出现未知工程根条目，可能存在 Editor 描述符或缓存'
    }
}

# 清单计入所有目录和文件（包括 .bdtool），并在遍历或哈希前拒绝每一个重解析点。
function Get-DesktopLookupInventory {
    Assert-SessionTarget $fixtureProject
    $inventory = [hashtable]::new([StringComparer]::Ordinal)
    $pending = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $pending.Push([IO.DirectoryInfo]::new($fixtureProject))
    while ($pending.Count) {
        foreach ($item in $pending.Pop().EnumerateFileSystemInfos()) {
            Confirm-Session (!(($item.Attributes -band [IO.FileAttributes]::ReparsePoint))) '工程清单存在重解析点'
            $key = [IO.Path]::GetRelativePath($fixtureProject, $item.FullName).Replace('\','/')
            if ($item -is [IO.DirectoryInfo]) {
                $inventory.Add($key, 'directory'); $pending.Push($item)
            } else {
                $inventory.Add($key, "file|$($item.Length)|$((Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash)")
            }
        }
    }
    $inventory
}

# 截面都使用全量路径/类型/字节摘要，不能用条数相同替代字节不变。
function Assert-DesktopLookupInventory($Expected, $Actual, [string]$Stage) {
    Confirm-Session ($Expected.Count -eq $Actual.Count) "${Stage}：目录或文件数量变化"
    foreach ($key in $Expected.Keys) {
        Confirm-Session ($Actual.ContainsKey($key) -and $Actual[$key] -ceq $Expected[$key]) "${Stage}：目录或文件变化"
    }
}

# 不允许业务读取附带其他写入。只认从 MCP tool _meta 取得的 ID，不从磁盘倒推。
function Assert-DesktopBusinessWrites($Before, $After, [string]$Id, [bool]$WithOutput) {
    $matches = @($After.Keys | Where-Object { $_ -cmatch "\A\.bdtool/state/activity/[0-9]{8}/$Id\.json\z" })
    Confirm-Session ($matches.Count -eq 1 -and !$Before.ContainsKey($matches[0]) -and
        $After[$matches[0]].StartsWith('file|', [StringComparison]::Ordinal)) '业务调用缺少唯一同号 Activity 文件'
    $file = $matches[0]
    $expected = $Before.Clone()
    foreach ($folder in '.bdtool','.bdtool/state','.bdtool/state/activity',$file.Substring(0,$file.LastIndexOf('/'))) {
        if ($expected.ContainsKey($folder)) { Confirm-Session ($expected[$folder] -ceq 'directory') '审计父路径并非目录' }
        else { $expected.Add($folder, 'directory') }
    }
    # 仅大载荷成功案例可新增该号的固定输出文件；审核清单不采用 CLI 返回的自由路径。
    if ($WithOutput) {
        $artifact = ".bdtool/artifacts/$Id-output.json"
        Confirm-Session (!$Before.ContainsKey($artifact) -and !$Before.ContainsKey('.bdtool/artifacts') -and
            $After.ContainsKey($artifact) -and $After[$artifact].StartsWith('file|',[StringComparison]::Ordinal)) '缺少唯一同号外置文件'
        $expected.Add('.bdtool/artifacts','directory'); $expected.Add($artifact,$After[$artifact])
    }
    $expected.Add($file, $After[$file])
    Assert-DesktopLookupInventory $expected $After 'workspace.read 仅写该号审计与预期附件'
}

# 两种回读资源共用信封检查；正文留在内存，不输出 URI 或原始响应。
function Read-DesktopActivityResource($Session, [string]$Uri) {
    $resource = Get-SessionRpcResult (Invoke-SessionRpc $Session 'resources/read' @{uri=$uri}) 'resources/read'
    $contents = $resource['contents']
    Confirm-Session ($contents -is [array] -and $contents.Count -eq 1 -and
        $contents[0]['uri'] -ceq $uri -and $contents[0]['mimeType'] -ceq 'application/json' -and
        $contents[0]['text'] -is [string] -and !$resource.Contains('_meta')) '回读资源外壳不符'
    try { Read-JsonObject $contents[0]['text'] } catch { Confirm-Session $false '资源正文不是唯一 JSON 对象' }
}

# 保留原五字段比较：精确键集合、四个字符串、一个整数，均来自同连接资源与同号 CLI。
function Read-DesktopLookupSummary($Session, [string]$Id, $History) {
    $summary = Read-DesktopActivityResource $Session "bdtool://activity/$Id"
    $keys = @('activityId','operationId','source','status','exitCode')
    Confirm-Session ($summary.Count -eq $keys.Count -and @($summary.Keys | Where-Object { $_ -cnotin $keys }).Count -eq 0) '资源未精确投影五字段'
    foreach ($key in $keys) {
        $type = if ($key -ceq 'exitCode') { [long] } else { [string] }
        Confirm-Session ($summary[$key] -is $type -and $History[$key] -is $type -and
            $summary[$key] -ceq $History[$key]) "同连接资源与 CLI 的 $key 不符"
    }
    $summary
}

# 此合成用例只允许零条或唯一 output 声明。CLI 的引用已在外置用例中独立核对实际文件字节，
# 这里从同号历史提取六个期望值，拒绝缺失槽位或额外引用，而不是用 MCP 的输出当自己的期望。
function Read-DesktopLookupAttachments($Session, [string]$Id, $History, [bool]$WithOutput) {
    $inputPayload = $History['input']; $outputPayload = $History['output']
    Confirm-Session ($inputPayload -is [Collections.IDictionary] -and $inputPayload.Contains('artifact') -and
        $null -eq $inputPayload['artifact'] -and $outputPayload -is [Collections.IDictionary] -and
        $outputPayload.Contains('artifact') -and $History.Contains('stdoutArtifact') -and
        $null -eq $History['stdoutArtifact'] -and $History.Contains('stderrArtifact') -and
        $null -eq $History['stderrArtifact'] -and $History['artifacts'] -is [array] -and
        $History['artifacts'].Count -eq 0) 'CLI 附件槽位缺失或出现额外引用'
    $reference = $outputPayload['artifact']
    $expected = @()
    if ($WithOutput) {
        Confirm-Session ($reference -is [Collections.IDictionary] -and $reference['artifactId'] -is [string] -and
            $reference['artifactId'] -cmatch '\Aart-[0-9a-f]{16}\z') 'CLI 外置附件 ID 不符合声明契约'
        $expected = @([ordered]@{
            kind='output'; artifactId=$reference['artifactId']; contentType=$reference['contentType']
            declaredSizeBytes=[long]$reference['sizeBytes']; declaredSha256=$reference['sha256']; state='declared'
        })
    } else {
        Confirm-Session ($null -eq $reference) 'CLI 内联记录不应有输出引用'
    }

    $resource = Read-DesktopActivityResource $Session "bdtool://activity/$Id/attachments"
    $rows = $resource['attachments']
    Confirm-Session ($resource.Count -eq 2 -and 'activityId' -cin $resource.Keys -and 'attachments' -cin $resource.Keys -and
        $resource['activityId'] -is [string] -and $resource['activityId'] -ceq $Id -and
        $rows -is [array] -and $rows.Count -eq $expected.Count) '同连接附件资源的关联号、外壳或行数不符'
    for ($i = 0; $i -lt $expected.Count; $i++) {
        $row = $rows[$i]; $expectedRow = $expected[$i]
        Confirm-Session ($row -is [Collections.IDictionary] -and $row.Count -eq $expectedRow.Count -and
            @($row.Keys | Where-Object { $_ -cnotin $expectedRow.Keys }).Count -eq 0) 'MCP 附件声明未精确返回六字段'
        foreach ($key in $expectedRow.Keys) {
            $type = if ($key -ceq 'declaredSizeBytes') { [long] } else { [string] }
            Confirm-Session ($row[$key] -is $type -and $row[$key] -ceq $expectedRow[$key]) "MCP 与同号 CLI 声明的 $key 不符"
        }
    }
    return ,$expected # 不能把合法空数组折叠成 null，也不能把单行折叠成对象。
}

# 重用会话启动器的清空环境规则；用非项目工作目录证明 Desktop 没有依赖当前目录兜底。
function New-DesktopLookupStart([string]$Program, [switch]$Visible) {
    $info = New-SessionHostStart $build.desktop $fixtureProject @() $false
    $info.FileName = $Program
    $info.ArgumentList.Clear()
    $info.WorkingDirectory = $run
    $info.Environment['DOTNET_ROOT'] = $DotnetRoot
    $info.Environment['DOTNET_DISABLE_GUI_ERRORS'] = '1'
    if ($Visible) {
        $info.CreateNoWindow = $false; $info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Normal
        $info.Environment['BDTOOL_PROJECT_PATH'] = $fixtureProject
        $info.Environment['BDTOOL_UNITY_EDITOR_PATH'] = ''
        $info.Environment['UNITY_EDITOR_PATH'] = ''
    } else {
        $info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    }
    $info
}

# UIA 在单独无窗口的 MTA worker 内运行；即使系统 UIA 阻塞也能限时，只回收本轮子进程。
function Invoke-DesktopLookupUia($Desktop, [string]$Id, [string]$FailedId, [string]$MissingId, [array]$ExpectedAttachments) {
    Assert-IsolatedProbePath $uiaHelper -File
    $info = New-DesktopLookupStart $windowsPowerShell
    # 仅传已与同号 MCP 核对的六个公开声明值，不传历史对象、正文或路径。
    $info.Environment['BDTOOL_DESKTOP_EXPECTED_ATTACHMENTS'] = ConvertTo-Json -InputObject @{rows=$ExpectedAttachments} -Compress -Depth 4
    foreach ($arg in @('-NoLogo','-NoProfile','-MTA','-NonInteractive','-File',$uiaHelper,
        '-TargetProcessId',[string]$Desktop.Id,'-TargetStartTicks',[string]$Desktop.StartTime.ToUniversalTime().Ticks,'-ActivityId',$Id,'-FailedId',$FailedId,'-MissingId',$MissingId)) {
        $info.ArgumentList.Add($arg)
    }
    $worker = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $worker.StandardOutput.ReadToEndAsync()
        $stderr = $worker.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
        Confirm-Session ($worker.WaitForExit(120000)) 'UI Automation 工作进程超时'
        try {
            $null = $stderr.WaitAsync($ioTimeout).GetAwaiter().GetResult()
            $reply = Read-JsonObject ($stdout.WaitAsync($ioTimeout).GetAwaiter().GetResult())
        } catch { Confirm-Session $false 'UI Automation 未返回有效状态（检查交互会话及 Windows PowerShell 脚本策略）' }
        if ($worker.ExitCode -ne 0 -or $reply['state'] -cne 'read') {
            $failure = switch -CaseSensitive ($reply['state']) {
                'visible-window-not-found' { '未找到脚本启动的可见 WPF 窗口；检查交互桌面及 .NET Desktop Runtime' }
                'activity-navigation-unavailable' { '可见 Activity 导航 ModuleNavigation/activity 不可用' }
                'activity-input-unavailable' { 'Activity 输入框不可用' }
                'activity-submit-unavailable' { 'Activity 查找按钮不可用；检查工程绑定' }
                'activity-lookup-rejected' { 'WPF 页面显示查找失败状态' }
                'activity-result-incomplete' { 'WPF 页面未呈现完整的五字段' }
                'activity-attachments-incomplete' { 'WPF 窗口的附件状态、行数或六字段不符' }
                'activity-attachment-expectations-invalid' { 'UIA 未收到有效的附件期望' }
                'activity-reset-incomplete' { '提交前没有呈现新编号对应的初始空态' }
                'activity-missing-incomplete' { '不存在编号未得到无旧摘要或附件的固定未找到状态' }
                'activity-controls-changed' { '验收中窗口或页面控件被替换' }
                'ambiguous-control' { '出现多个同 ID 的可见控件' }
                'desktop-exited' { 'Desktop 在 UIA 验收期间退出' }
                default { '无法在同一交互会话内使用 UI Automation 驱动本轮窗口' }
            }
            Confirm-Session $false $failure
        }
        Confirm-Session ($reply.Count -eq 4 -and $reply['completed'] -is [System.Collections.IDictionary] -and
            $reply['failed'] -is [System.Collections.IDictionary] -and $reply['missingCleared'] -is [bool] -and
            $reply['missingCleared']) '窗口未完成三态验收'
        $reply
    } finally { Stop-SessionHost $worker }
}

Confirm-Session ($IsWindows -and [Environment]::UserInteractive -and (Get-Process -Id $PID).SessionId -ne 0) '没有交互 Windows 桌面；未执行真实窗口验收'
$area = 'E:\AI\BDTools\M7TestArea'
Assert-IsolatedProbePath $area
Assert-IsolatedProbePath $PSScriptRoot
Confirm-Session ([IO.DriveInfo]::new('E').DriveType -eq [IO.DriveType]::Fixed) 'E 盘不是本地固定卷'
$build = Get-DesktopLookupBuild
$dotnet = [IO.Path]::Combine($DotnetRoot, 'dotnet.exe')
if ($DotnetRoot -ieq 'C:\Program Files\dotnet') { Assert-DesktopSystemPath $dotnet -File }
else { Assert-IsolatedProbePath $dotnet -File }
# 主机只从选中的安装目录解析运行时；先拒绝运行时树中的重解析点。
foreach ($folder in 'host','shared') { Assert-PlainPackage (Join-Path $DotnetRoot $folder) }
$windowsDirectory = [IO.Path]::GetDirectoryName([Environment]::SystemDirectory)
foreach ($value in $env:SystemRoot,$env:WINDIR) {
    Confirm-Session (!$value -or $value -ieq $windowsDirectory) '宿主 Windows 系统目录环境不一致'
}
$windowsPowerShell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell/v1.0/powershell.exe'
Assert-DesktopSystemPath $windowsPowerShell -File
$uiaHelper = Join-Path $PSScriptRoot 'DesktopActivityLookupUia.ps1'
Assert-IsolatedProbePath $uiaHelper -File

$ioTimeout = [TimeSpan]::FromSeconds(30)
$run = (New-Item -ItemType Directory -Path (Join-Path $area ('desktop-activity-' + [guid]::NewGuid().ToString('N')))).FullName
Assert-IsolatedProbePath $run
$fixtureProject = Join-Path $run 'project'
$tempDir = Join-Path $run 'tmp'; $privateHome = Join-Path $run 'home'
$noEditor = Join-Path $run 'absent-unity-cli.exe'
$assets = Join-Path $fixtureProject 'Assets'
foreach ($directory in $assets,$tempDir,$privateHome) { [void][IO.Directory]::CreateDirectory($directory) }
Assert-SessionTarget $fixtureProject
$relativePath = 'Assets/sample.txt'
$fixtureText = if ($ExternalOutput) { 'p1-synthetic-line;' * 4800 } else { 'Synthetic Desktop Activity fixture.' }
[IO.File]::WriteAllText((Join-Path $fixtureProject $relativePath), $fixtureText)
$before = Get-DesktopLookupInventory
Confirm-Session ($before.Count -eq 2 -and $before.ContainsKey('Assets') -and $before.ContainsKey($relativePath)) '新造工程包含预期以外的条目'

# 用服务端实际签发的关联号串起业务响应、项目审计及同连接资源，不从文件名倒推。
function Invoke-DesktopBusinessCase($Session, $Previous, [string]$Path, [bool]$Fails) {
    $wire = Get-SessionRpcResult (Invoke-SessionRpc $Session 'tools/call' @{
        name='workspace.read'; arguments=@{relativePath=$Path}
    }) 'workspace.read'
    Assert-DiagnosisMcpWire $wire $Fails
    $id = Get-IsolatedMcpInvocationId $wire
    $result = $wire['structuredContent']
    $status = if ($Fails) { 'failed' } else { 'completed' }
    $exit = if ($Fails) { 2 } else { 0 }
    Confirm-Session ($result['status'] -ceq $status -and $result['warnings'].Count -eq 0 -and
        $result['changedAssets'].Count -eq 0 -and $result['artifacts'].Count -eq 0) '业务结果或副作用不符'
    if ($Fails) {
        Confirm-Session ($result['errors'].Count -eq 1 -and $result['errors'][0]['code'] -ceq 'NOT_FOUND') '缺文件未产生预期业务错误'
    } else {
        Confirm-Session ($result['errors'].Count -eq 0 -and $result['data']['relativePath'] -ceq $Path -and
            $result['data']['content'] -ceq $fixtureText) '成功响应与合成数据不符'
    }
    $after = Get-DesktopLookupInventory
    $withOutput = $ExternalOutput -and !$Fails
    Assert-DesktopBusinessWrites $Previous $after $id $withOutput
    $history = Invoke-SessionCli $fixtureProject @('activity','show',$id,'--editor-provider','akio')
    Confirm-Session ($history['activityId'] -ceq $id -and $history['traceId'] -ceq $id -and
        $history['operationId'] -ceq 'workspace.read' -and $history['source'] -ceq 'mcp' -and
        $history['providerId'] -ceq 'local' -and $history['status'] -ceq $status -and
        $history['exitCode'] -is [long] -and $history['exitCode'] -eq $exit) 'CLI 查到的业务身份或终态不符'
    $external = $null
    if ($withOutput) {
        Confirm-Session ($history.Contains('error') -and $null -eq $history['error']) '成功的外置输出历史却记录错误'
        $external = Assert-DesktopExternalOutput $fixtureProject $run $id $history $result
        Confirm-Session ($external -is [System.Collections.IDictionary] -and $external.Count -eq 4 -and
            $external['bytes'] -gt 65536 -and $external['bytes'] -le 1MB) '外置校验未产生预期收据'
        foreach ($key in 'match','missingCopy','sameLengthMismatch') {
            Confirm-Session ($external[$key] -is [bool] -and $external[$key]) '外置正反例未全部验证'
        }
    } else {
        Assert-DiagnosisAuditOutput $history $result
    }
    Assert-DesktopLookupInventory $after (Get-DesktopLookupInventory) 'CLI 回读'
    $summary = Read-DesktopLookupSummary $Session $id $history
    $attachments = Read-DesktopLookupAttachments $Session $id $history $withOutput
    Assert-DesktopLookupInventory $after (Get-DesktopLookupInventory) '同连接 MCP 摘要和附件回读'
    @{summary=$summary; attachments=$attachments; inventory=$after; external=$external}
}

$mcp = Start-SessionMcp $fixtureProject
try {
    Assert-DesktopLookupInventory $before (Get-DesktopLookupInventory) 'MCP 握手'
    $success = Invoke-DesktopBusinessCase $mcp $before $relativePath $false
    $failure = Invoke-DesktopBusinessCase $mcp $success.inventory 'Assets/missing.txt' $true
    $afterAudit = $failure.inventory
    $missingId = [guid]::NewGuid().ToString('N')
    $ids = @($success.summary.activityId,$failure.summary.activityId,$missingId)
    Confirm-Session (@($ids | Sort-Object -Unique).Count -eq 3) '三态编号不独立'
    $missing = Invoke-SessionCli $fixtureProject @('activity','show',$missingId,'--editor-provider','akio') 2
    Confirm-Session ($missing['status'] -ceq 'failed' -and $missing['errors'].Count -eq 1 -and
        $missing['errors'][0]['code'] -ceq 'NOT_FOUND') '无记录编号未被 CLI 拒绝'
    Assert-DesktopLookupInventory $afterAudit (Get-DesktopLookupInventory) 'CLI 未找到'
    $uri = "bdtool://activity/$missingId"
    $missingCode = Get-SessionRpcError (Invoke-SessionRpc $mcp 'resources/read' @{uri=$uri}) $uri '不存在的关联号'
    Confirm-Session ($missingCode -eq -32602) '未知编号未返回预期的 MCP 错误码'
    Assert-DesktopLookupInventory $afterAudit (Get-DesktopLookupInventory) 'MCP 未找到'
    Complete-SessionMcp $mcp
} finally { Stop-SessionHost $mcp.Process }

Assert-DesktopLookupInventory $afterAudit (Get-DesktopLookupInventory) 'Desktop 启动前'
$desktop = [Diagnostics.Process]::Start((New-DesktopLookupStart $build.desktop -Visible))
try {
    $stdout = $desktop.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
    $stderr = $desktop.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
    $observed = Invoke-DesktopLookupUia $desktop $ids[0] $ids[1] $ids[2] $success.attachments
    foreach ($case in $success,$failure) {
        $summary = $case.summary
        $fields = $observed[$summary.status]
        $keys = @('OperationId','Source','Status','ExitCode')
        # UIA 已在同一采样内精确比对 ActivityId，回包只带结论，不回显完整关联号。
        $replyKeys = $keys + @('activityIdMatched','attachmentRows')
        Confirm-Session ($fields.Count -eq $replyKeys.Count -and
            @($fields.Keys | Where-Object { $_ -cnotin $replyKeys }).Count -eq 0 -and
            $fields['activityIdMatched'] -is [bool] -and $fields['activityIdMatched'] -and
            $fields['attachmentRows'] -is [long] -and $fields['attachmentRows'] -eq $case.attachments.Count) 'UIA 未确认关联号、摘要字段或附件行数'
        foreach ($key in $keys) {
            $jsonKey = [char]::ToLowerInvariant($key[0]) + $key.Substring(1)
            $expected = if ($key -ceq 'ExitCode') { $summary.exitCode.ToString([Globalization.CultureInfo]::InvariantCulture) } else { $summary[$jsonKey] }
            Confirm-Session ($fields[$key] -is [string] -and $fields[$key] -ceq $expected) "真实窗口与同号资源/CLI 的 $key 不符"
        }
    }
    Assert-DesktopLookupInventory $afterAudit (Get-DesktopLookupInventory) 'Desktop 窗口回读后'
    Confirm-Session ($desktop.CloseMainWindow() -and $desktop.WaitForExit(10000) -and $desktop.ExitCode -eq 0) '未能正常关闭本轮 Desktop 窗口'
    $null = $stdout.WaitAsync($ioTimeout).GetAwaiter().GetResult()
    $null = $stderr.WaitAsync($ioTimeout).GetAwaiter().GetResult()
} finally { Stop-SessionHost $desktop }

$final = Get-DesktopLookupInventory
Assert-DesktopLookupInventory $afterAudit $final 'Desktop 退出后'
$finalBuild = Get-DesktopLookupBuild
Confirm-Session ($build.sha256 -ceq $finalBuild.sha256 -and $build.desktopSha256 -ceq $finalBuild.desktopSha256) '宿主构建在验收期间改变'
[ordered]@{
    buildSha256=$build.sha256; desktopSha256=$build.desktopSha256; sharedAssemblies=$build.shared
    operation='workspace.read'; source='mcp'; provider='local'; runName='desktop-activity-synthetic'
    transport='real stdio + CLI + visible WPF/UIA'; sameWindow=$true; matchedFieldsPerRecord=5
    attachmentComparison='same Activity: CLI history + same-session MCP declarations + Desktop UIA'
    records=@(foreach ($case in $success,$failure) {
        $fields=$observed[$case.summary.status]
        [ordered]@{
            resourceStatus=$case.summary.status; resourceExitCode=$case.summary.exitCode
            desktopStatus=$fields.Status; desktopExitCode=$fields.ExitCode; attachmentRows=$fields.attachmentRows
            attachmentState=if ($fields.attachmentRows -eq 0) { 'legal-empty' } else { 'declared' }
            matchedFieldsPerAttachment=if ($fields.attachmentRows -eq 0) { 0 } else { 6 }
        }
    })
    missingCliError=$missing['errors'][0]['code']; missingRpcError=$missingCode; missingCleared=$observed['missingCleared']
    initialManifest=(Get-DiagnosisDigest @($before.GetEnumerator() | ForEach-Object { "$($_.Key)|$($_.Value)" } | Sort-Object -CaseSensitive))
    afterBusinessManifest=(Get-DiagnosisDigest @($afterAudit.GetEnumerator() | ForEach-Object { "$($_.Key)|$($_.Value)" } | Sort-Object -CaseSensitive))
    finalManifest=(Get-DiagnosisDigest @($final.GetEnumerator() | ForEach-Object { "$($_.Key)|$($_.Value)" } | Sort-Object -CaseSensitive))
    externalOutput=$success.external; businessArtifactFilesAdded=[int]$ExternalOutput.IsPresent
    businessAuditFilesAdded=2; readbackFileChanges=0; editorUsed=$false
} | ConvertTo-Json -Compress -Depth 4

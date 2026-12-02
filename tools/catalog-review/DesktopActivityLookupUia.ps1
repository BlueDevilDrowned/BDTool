#requires -Version 5.1
# 由隔离验收启动；在无窗口的 MTA worker 内用系统 UIA，只操作同会话、同 PID 的 WPF 主窗口。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][int]$TargetProcessId,
    [Parameter(Mandatory)][long]$TargetStartTicks,
    [Parameter(Mandatory)][ValidatePattern('(?-i:\A[0-9a-f]{32}\z)')][string]$ActivityId,
    [Parameter(Mandatory)][ValidatePattern('(?-i:\A[0-9a-f]{32}\z)')][string]$FailedId,
    [Parameter(Mandatory)][ValidatePattern('(?-i:\A[0-9a-f]{32}\z)')][string]$MissingId
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# 父进程仅消费一行 JSON；不传出 WPF 文案、异常或不符合公共协议形状的文本。
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

# 默认只接受唯一可见控件。仅在 Ready 附件区内读取可能被页面外层滚动裁掉的 UIA 元素。
function Find-VisibleControl($Scope, [string]$Id, [switch]$IncludeOffscreen) {
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    $found = @($Scope.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { $_.Current.ProcessId -eq $TargetProcessId -and ($IncludeOffscreen -or !$_.Current.IsOffscreen) })
    if ($found.Count -gt 1) { throw 'ambiguous-control' }
    if ($found.Count -eq 1) { $found[0] }
}

# 加载、绑定和进程显示是异步的；只有实际读到目标才通过，不把 UIA 缺失降级成模拟。
function Wait-VisibleCondition([scriptblock]$Probe, [string]$Failure) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $process.Refresh()
        if ($process.HasExited) { throw 'desktop-exited' }
        try {
            $value = & $Probe
            if ($null -ne $value) { return $value }
        } catch [System.Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt 12)
    throw $Failure
}

# 换号后必须等固定提示和结果区同时复位；即使旧控件显示空字符串，也不当成已隐藏。
function Test-ActivityFieldsHidden {
    foreach ($key in $fieldPatterns.Keys) {
        if ($null -ne (Find-VisibleControl $window "ActivityLookup$key")) { return $false }
    }
    foreach ($id in 'ActivityAttachments','ActivityAttachmentsStatus','ActivityAttachmentsList','ActivityAttachmentRow') {
        if ($null -ne (Find-VisibleControl $window $id)) { return $false }
    }
    return $true
}

# 区分合法空声明和不支持/损坏；先查固定文案，再从列表查实际行数和独立的六个 UIA 控件。
# 附件行不虚拟化，故无需滚动或切换焦点，亦不会跳过被窗口裁掉的字段或多余行。
function Test-ActivityAttachments([array]$Expected) {
    $group = Find-VisibleControl $window 'ActivityAttachments' -IncludeOffscreen
    if ($null -eq $group) { return $false }
    $notice = Find-VisibleControl $group 'ActivityAttachmentsNotice' -IncludeOffscreen
    $status = Find-VisibleControl $group 'ActivityAttachmentsStatus' -IncludeOffscreen
    $list = Find-VisibleControl $group 'ActivityAttachmentsList' -IncludeOffscreen
    $expectedStatus = if ($Expected.Count -eq 0) { '未记录附件声明。' } else { '已记录 1 项附件声明。' }
    if ($null -eq $notice -or $notice.Current.Name -cne '仅展示附件声明；不读取正文，未验证内容。' -or
        $null -eq $status -or $status.Current.Name -cne $expectedStatus -or $null -eq $list) { return $false }

    # 按 ListItem 类型计数，而不是只计数含预期 AutomationId 的行，防止额外行因 ID 错误而漏检。
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
    $rows = @($list.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { $_.Current.ProcessId -eq $TargetProcessId })
    if ($rows.Count -ne $Expected.Count) { return $false }
    for ($i = 0; $i -lt $rows.Count; $i++) {
        foreach ($field in $attachmentFields.GetEnumerator()) {
            $element = Find-VisibleControl $rows[$i] $field.Value -IncludeOffscreen
            if ($null -eq $element -or $element.Current.Name -cne [string]($Expected[$i].($field.Key))) { return $false }
        }
    }
    return $true
}

# 始终检查初次绑定的窗口、导航和输入区；页面重建或切页时不换目标继续探测。
function Test-ActivityLookupView([switch]$WithMessage) {
    if ($process.MainWindowHandle -ne $windowHandle -or $window.Current.IsOffscreen) { throw 'activity-controls-changed' }
    if (!$selection.Current.IsSelected) { return $false }
    foreach ($anchor in $anchors.GetEnumerator()) {
        # 读取成功时解释为空，UIA 可能不再把该 TextBlock 报为可见。
        if (!$WithMessage -and $anchor.Key -ceq 'ActivityLookupStateMessage') { continue }
        $visible = Find-VisibleControl $window $anchor.Key
        if ($null -eq $visible) { return $false }
        if (!$anchor.Value.Equals($visible)) { throw 'activity-controls-changed' }
    }
    return $true
}

$fieldPatterns = [ordered]@{
    ActivityId = '[0-9a-f]{32}'
    OperationId = '[a-z.]{1,64}'
    Source = 'mcp|cli'
    Status = '[A-Za-z]{1,32}'
    ExitCode = '-?[0-9]{1,10}'
}

$attachmentFields = [ordered]@{
    kind='AttachmentKind'; artifactId='AttachmentArtifactId'; contentType='AttachmentContentType'
    declaredSizeBytes='AttachmentDeclaredSizeBytes'; declaredSha256='AttachmentDeclaredSha256'; state='AttachmentState'
}

$stage = 'activity-ids-not-distinct'
$process = $null
try {
    if ($ActivityId -ceq $FailedId -or $ActivityId -ceq $MissingId -or $FailedId -ceq $MissingId) { throw $stage }
    $stage = 'activity-attachment-expectations-invalid'
    # 父进程从同号 CLI 和 MCP 得到期望；环境里只有合成案例允许的公开声明字段。
    $request = ConvertFrom-Json -InputObject $env:BDTOOL_DESKTOP_EXPECTED_ATTACHMENTS
    $successAttachments = $request.rows
    if ($successAttachments -isnot [array] -or $successAttachments.Count -gt 1) { throw $stage }
    if ($successAttachments.Count -eq 1) {
        $row = $successAttachments[0]
        $keys = @($row.PSObject.Properties.Name)
        # Windows PowerShell 5.1 将小 JSON 整数解析为 Int32；不接受字符串或浮点值。
        $declaredSize = $row.declaredSizeBytes
        $sizeOk = $declaredSize -is [int] -or $declaredSize -is [long]
        if ($keys.Count -ne $attachmentFields.Count -or @($keys | Where-Object { $_ -cnotin $attachmentFields.Keys }).Count -ne 0 -or
            $row.kind -cne 'output' -or $row.artifactId -cnotmatch '\Aart-[0-9a-f]{16}\z' -or
            $row.contentType -cne 'application/json' -or !$sizeOk -or $declaredSize -le 64KB -or
            $declaredSize -gt 1MB -or $row.declaredSha256 -cnotmatch '\A[0-9a-f]{64}\z' -or
            $row.state -cne 'declared') { throw $stage }
    }
    $stage = 'interactive-desktop-required'
    $sessionId = (Get-Process -Id $PID).SessionId
    if (![Environment]::UserInteractive -or $sessionId -eq 0) { throw $stage }
    $stage = 'uia-unavailable'
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    $stage = 'target-process-mismatch'
    $process = [Diagnostics.Process]::GetProcessById($TargetProcessId)
    if ($process.SessionId -ne $sessionId -or $process.StartTime.ToUniversalTime().Ticks -ne $TargetStartTicks) { throw $stage }

    $stage = 'visible-window-not-found'
    $window = Wait-VisibleCondition {
        $handle = $process.MainWindowHandle
        if ($handle -ne [IntPtr]::Zero) {
            $element = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
            if ($element.Current.ProcessId -eq $TargetProcessId -and !$element.Current.IsOffscreen -and
                $element.Current.ControlType -eq [System.Windows.Automation.ControlType]::Window) { $element }
        }
    } $stage
    $stage = 'activity-navigation-unavailable'
    $item = Wait-VisibleCondition {
        $nav = Find-VisibleControl $window 'ModuleNavigation'
        if ($null -ne $nav) { Find-VisibleControl $nav 'activity' }
    } $stage
    $windowHandle = [IntPtr]$window.Current.NativeWindowHandle
    $selection = $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    $selection.Select()

    $stage = 'activity-input-unavailable'
    $inputBox = Wait-VisibleCondition { Find-VisibleControl $window 'ActivityLookupId' } $stage
    $inputValue = $inputBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $stage = 'activity-submit-unavailable'
    $submit = Wait-VisibleCondition { Find-VisibleControl $window 'ActivityLookupSubmit' } $stage
    $invoke = $submit.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $stage = 'activity-state-unavailable'
    $title = Wait-VisibleCondition { Find-VisibleControl $window 'ActivityLookupStateTitle' } $stage
    $message = Wait-VisibleCondition { Find-VisibleControl $window 'ActivityLookupStateMessage' } $stage
    $anchors = [ordered]@{
        ActivityLookupId = $inputBox
        ActivityLookupSubmit = $submit
        ActivityLookupStateTitle = $title
        ActivityLookupStateMessage = $message
    }

    $reply = [ordered]@{state='read'}
    foreach ($lookup in @(
        @{ Id=$ActivityId; Status='completed'; Attachments=$successAttachments }
        @{ Id=$FailedId; Status='failed'; Attachments=@() }
        @{ Id=$MissingId; Status=$null }
    )) {
        $stage = 'activity-reset-incomplete'
        if (!(Test-ActivityLookupView)) { throw 'activity-controls-changed' }
        $inputValue.SetValue($lookup.Id)
        $null = Wait-VisibleCondition {
            if ((Test-ActivityLookupView -WithMessage) -and $inputValue.Current.Value -ceq $lookup.Id -and
                $title.Current.Name -ceq '按关联号查找 Activity' -and
                $message.Current.Name -ceq '输入 32 位小写关联号后执行查询。' -and
                (Test-ActivityFieldsHidden) -and $submit.Current.IsEnabled -and
                $inputValue.Current.Value -ceq $lookup.Id) { $true }
        } $stage
        $stage = 'activity-submit-unavailable'
        $invoke.Invoke()

        $isMissing = $null -eq $lookup.Status
        $stage = if ($isMissing) { 'activity-missing-incomplete' } else { 'activity-result-incomplete' }
        $observed = Wait-VisibleCondition {
            if (!(Test-ActivityLookupView -WithMessage:$isMissing) -or $inputValue.Current.Value -cne $lookup.Id) { return }
            $caption = $title.Current.Name
            if ($caption -cin @('无法读取 Activity','无法显示 Activity','Activity 查询不可用')) {
                throw 'activity-lookup-rejected'
            }
            if ($isMissing) {
                if ($caption -ceq '未找到 Activity' -and
                    $message.Current.Name -ceq '当前工程中没有此关联号对应的记录。' -and
                    (Test-ActivityFieldsHidden) -and $inputValue.Current.Value -ceq $lookup.Id -and
                    $title.Current.Name -ceq '未找到 Activity') { $true }
                return
            }
            if ($caption -ceq '未找到 Activity') { throw 'activity-lookup-rejected' }
            # 操作失败也应读取成功；先保持原五字段断言，再在同窗同号验证附件。
            if ($caption -cne '已读取 Activity') { return }
            $fields = [ordered]@{}
            foreach ($entry in $fieldPatterns.GetEnumerator()) {
                $element = Find-VisibleControl $window "ActivityLookup$($entry.Key)"
                if ($null -eq $element) { return }
                $name = $element.Current.Name
                if ($name -cnotmatch "\A(?:$($entry.Value))\z") { return }
                $fields[$entry.Key] = $name
            }
            if ($fields['ActivityId'] -cne $lookup.Id -or $fields['Status'] -cne $lookup.Status) { return }
            $script:stage = 'activity-attachments-incomplete'
            if ((Test-ActivityAttachments $lookup.Attachments) -and (Test-ActivityLookupView) -and
                $inputValue.Current.Value -ceq $lookup.Id -and $title.Current.Name -ceq '已读取 Activity') {
                $fields.Remove('ActivityId')
                $fields['activityIdMatched'] = $true
                $fields['attachmentRows'] = $lookup.Attachments.Count
                $fields # 仅返回已校验的公开摘要值和结论，不回传关联号或附件字段原值。
            }
        } $stage
        if ($isMissing) { $reply['missingCleared'] = $observed }
        else { $reply[$lookup.Status] = $observed }
    }
    [Console]::WriteLine((ConvertTo-Json -InputObject $reply -Compress))
    exit 0
} catch {
    if ($_.Exception.Message -cin @('activity-lookup-rejected','ambiguous-control','desktop-exited','activity-controls-changed')) {
        $stage = $_.Exception.Message
    }
    [Console]::WriteLine((ConvertTo-Json -InputObject @{state=$stage} -Compress))
    exit 2
} finally {
    if ($null -ne $process) { $process.Dispose() }
}

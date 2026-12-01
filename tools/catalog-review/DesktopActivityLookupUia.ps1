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

# 只接受唯一可见控件；导航与命令面板可能使用相同 ID，隐藏的副本不得参与定位。
function Find-VisibleControl($Scope, [string]$Id) {
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    $found = @($Scope.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { $_.Current.ProcessId -eq $TargetProcessId -and !$_.Current.IsOffscreen })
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

$stage = 'activity-ids-not-distinct'
$process = $null
try {
    if ($ActivityId -ceq $FailedId -or $ActivityId -ceq $MissingId -or $FailedId -ceq $MissingId) { throw $stage }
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
        @{ Id=$ActivityId; Status='completed' }
        @{ Id=$FailedId; Status='failed' }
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
            # 操作失败也应读取成功；只返回从当前控件读到、且与当前关联号匹配的五字段。
            if ($caption -cne '已读取 Activity') { return }
            $fields = [ordered]@{}
            foreach ($entry in $fieldPatterns.GetEnumerator()) {
                $element = Find-VisibleControl $window "ActivityLookup$($entry.Key)"
                if ($null -eq $element) { return }
                $name = $element.Current.Name
                if ($name -cnotmatch "\A(?:$($entry.Value))\z") { return }
                $fields[$entry.Key] = $name
            }
            if ($fields['ActivityId'] -ceq $lookup.Id -and $fields['Status'] -ceq $lookup.Status -and
                $inputValue.Current.Value -ceq $lookup.Id -and $title.Current.Name -ceq '已读取 Activity') { $fields }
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

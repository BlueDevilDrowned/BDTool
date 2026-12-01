#requires -Version 5.1
# 由隔离验收启动；在无窗口的 MTA worker 内用系统 UIA，只操作同会话、同 PID 的 WPF 主窗口。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][int]$TargetProcessId,
    [Parameter(Mandatory)][long]$TargetStartTicks,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{32}\z')][string]$ActivityId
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

$stage = 'interactive-desktop-required'
$process = $null
try {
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
    $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()

    $stage = 'activity-input-unavailable'
    $inputBox = Wait-VisibleCondition { Find-VisibleControl $window 'ActivityLookupId' } $stage
    $inputBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($ActivityId)
    $stage = 'activity-submit-unavailable'
    $submit = Wait-VisibleCondition {
        $button = Find-VisibleControl $window 'ActivityLookupSubmit'
        if ($null -ne $button -and $button.Current.IsEnabled) { $button }
    } $stage
    $submit.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()

    $stage = 'activity-result-incomplete'
    $fields = Wait-VisibleCondition {
        $title = Find-VisibleControl $window 'ActivityLookupStateTitle'
        if ($null -eq $title) { return }
        if ($title.Current.Name -cin @('未找到 Activity','无法读取 Activity','无法显示 Activity','Activity 查询不可用')) {
            throw 'activity-lookup-rejected'
        }
        if ($title.Current.Name -cne '已读取 Activity') { return }
        $out = [ordered]@{}
        foreach ($entry in ([ordered]@{ ActivityId='[0-9a-f]{32}'; OperationId='[a-z.]{1,64}'; Source='mcp|cli'; Status='[A-Za-z]{1,32}'; ExitCode='-?[0-9]{1,10}' }).GetEnumerator()) {
            $element = Find-VisibleControl $window "ActivityLookup$($entry.Key)"
            if ($null -eq $element -or $element.Current.Name -cnotmatch "\A(?:$($entry.Value))\z") { return }
            $out[$entry.Key] = $element.Current.Name
        }
        $out
    } $stage
    [Console]::WriteLine((ConvertTo-Json -InputObject @{state='read'; fields=$fields} -Compress))
    exit 0
} catch {
    if ($_.Exception.Message -cin @('activity-lookup-rejected','ambiguous-control','desktop-exited')) { $stage = $_.Exception.Message }
    [Console]::WriteLine((ConvertTo-Json -InputObject @{state=$stage} -Compress))
    exit 2
} finally {
    if ($null -ne $process) { $process.Dispose() }
}
